// GPU compositor (Direct3D 11; WARP fallback). Copyright (c) 2026 KotorinChunChun. MIT License.
//
// The compositor is a stateless "scene description -> image" function. It keeps no notion
// of a current scene: program and preview are produced by separate render calls with their
// own scene descriptions, so nothing of one can leak into the other. The only shared state
// is the image of each input slot.
//
// Threading: set_input may be called from any thread concurrently with render. It only swaps
// a frame reference under a short lock; the GPU upload happens on the rendering thread, at
// most once per distinct frame (pointer + sequence). Render calls are serialised internally.
#include "common.h"
#include "comp_d3d.h"
#include "compositor_shaders.h"
#include "placeholder.h"
#include <d3dcompiler.h>
#include <algorithm>
#include <cmath>
#include <condition_variable>
#include <cstring>
#include <functional>
#include <mutex>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;
using namespace lcm;
using namespace lcm::comp;

namespace {

enum class UploadMode { UpdateNv12, DynamicNv12, StagingNv12, Planar };

struct LayerCB {
    float dest_px[4];
    float src_rect[4];
    float rt_size[4];
    float adj0[4];
    float adj1[4];
    float taps[4];
    float border_color[4];
    float src_size[4];
};
static_assert(sizeof(LayerCB) % 16 == 0);

struct OutCB {
    float mixp[4];
    uint32_t dims[4];
};

struct SlotGpu {
    ComPtr<ID3D11Texture2D> tex;    // NV12 (or Y plane R8 in planar mode)
    ComPtr<ID3D11Texture2D> tex_uv; // planar mode only (R8G8, half size)
    ComPtr<ID3D11Texture2D> staging[2];
    int staging_next = 0;
    ComPtr<ID3D11ShaderResourceView> srv_y, srv_uv;
    int32_t w = 0, h = 0;
    uint64_t uploaded_gen = 0; // InputSlot::gen of the image in tex (0 = none)
    ComPtr<ID3D11Texture2D> ph_tex;
    ComPtr<ID3D11ShaderResourceView> ph_srv;
};

struct RtPair {
    ComPtr<ID3D11Texture2D> tex;
    ComPtr<ID3D11RenderTargetView> rtv;
    ComPtr<ID3D11ShaderResourceView> srv;
};

// Raw output buffer written by the conversion compute shader, and its CPU copy.
struct Readback {
    ComPtr<ID3D11Buffer> buf;
    ComPtr<ID3D11UnorderedAccessView> uav;
    ComPtr<ID3D11Buffer> staging;
    uint32_t bytes = 0;
};

struct Targets {
    int32_t w = 0, h = 0;
    uint64_t last_use = 0;
    RtPair scene[2];
    Readback nv12, bgra;
};

constexpr int kPlaceholderW = 1280;
constexpr int kPlaceholderH = 720;
constexpr int kMaxTaps = 8;             // per axis; full coverage up to 16:1 reduction
constexpr size_t kMaxTargetSets = 4;    // distinct output sizes kept (program, preview, ...)
constexpr float kRectEps = 1e-4f;

bool Finite(float v) { return std::isfinite(v); }
bool InRange(float v, float lo, float hi) { return Finite(v) && v >= lo && v <= hi; }

bool ValidLayer(const lcm_layer& l) {
    if (l.input_slot < 0 || l.input_slot >= LCM_MAX_INPUT_SLOTS) return false;
    const lcm_rect_f& s = l.source;
    if (!Finite(s.x) || !Finite(s.y) || !Finite(s.w) || !Finite(s.h)) return false;
    if (s.x < -kRectEps || s.y < -kRectEps || s.w <= 0 || s.h <= 0 || s.x + s.w > 1 + kRectEps || s.y + s.h > 1 + kRectEps) return false;
    const lcm_rect_f& d = l.dest;
    if (!InRange(d.x, -4, 4) || !InRange(d.y, -4, 4) || !InRange(d.w, 0, 8) || !InRange(d.h, 0, 8)) return false;
    if (!InRange(l.opacity, 0, 1)) return false;
    const lcm_color_adjust& a = l.adjust;
    return InRange(a.brightness, -1, 1) && InRange(a.contrast, 0, 2) && InRange(a.saturation, 0, 2) &&
           InRange(a.hue_degrees, -180, 180) && InRange(a.gamma, 0.2f, 5);
}

bool ValidScene(const lcm_scene_desc* s) {
    if (!s || s->layer_count < 0 || s->layer_count > LCM_MAX_LAYERS) return false;
    for (int i = 0; i < s->layer_count; ++i)
        if (!ValidLayer(s->layers[i])) return false;
    return true;
}

// Integer destination rectangle; false when nothing would be drawn.
bool DestPixels(const lcm_layer& l, int32_t W, int32_t H, float out[4]) {
    if (l.opacity <= 0.0f) return false;
    const long x0 = std::lround(static_cast<double>(l.dest.x) * W);
    const long y0 = std::lround(static_cast<double>(l.dest.y) * H);
    const long x1 = std::lround(static_cast<double>(l.dest.x + l.dest.w) * W);
    const long y1 = std::lround(static_cast<double>(l.dest.y + l.dest.h) * H);
    if (x1 <= x0 || y1 <= y0 || x1 <= 0 || y1 <= 0 || x0 >= W || y0 >= H) return false;
    out[0] = static_cast<float>(x0);
    out[1] = static_cast<float>(y0);
    out[2] = static_cast<float>(x1 - x0);
    out[3] = static_cast<float>(y1 - y0);
    return true;
}

UploadMode ModeFromEnv() {
    const std::wstring v = GetEnv(L"LCM_COMPOSITOR_UPLOAD");
    if (v == L"dynamic") return UploadMode::DynamicNv12;
    if (v == L"staging") return UploadMode::StagingNv12;
    if (v == L"planar") return UploadMode::Planar;
    if (v == L"update") return UploadMode::UpdateNv12;
    // Default: dynamic NV12 + WRITE_DISCARD with a parallel row copy was the fastest on
    // Intel UHD 770 (single copy into GPU-visible memory, no extra GPU copy). Falls back to
    // UpdateSubresource when the driver refuses dynamic NV12 textures.
    return UploadMode::DynamicNv12;
}

void CopyRows(uint8_t* dst, size_t dst_pitch, const uint8_t* src, size_t src_pitch, size_t row_bytes, int rows) {
    if (dst_pitch == src_pitch && row_bytes == src_pitch) {
        std::memcpy(dst, src, src_pitch * rows);
        return;
    }
    for (int r = 0; r < rows; ++r) std::memcpy(dst + dst_pitch * r, src + src_pitch * r, row_bytes);
}

// Small persistent worker pool for the large CPU copies (input upload into mapped GPU memory,
// output readback). One thread copies ~5-8 GB/s into/out of write-combined memory; a 4K NV12
// frame is 12 MB, so splitting the rows over a few cores cuts the copy time accordingly.
class CopyPool {
public:
    explicit CopyPool(unsigned workers) {
        // hardware_concurrency reports the machine, not our process affinity.
        // On two CPUs the render thread should never wait for a second copy worker.
        DWORD_PTR mask = 0, system = 0;
        if (GetProcessAffinityMask(GetCurrentProcess(), &mask, &system)) {
            unsigned available = 0;
            while (mask) { ++available; mask &= mask - 1; }
            if (available <= 2) return;
            workers = std::min(workers, available / 2);
        }
        for (unsigned i = 0; i < workers; ++i) threads_.emplace_back([this] { Run(); });
    }
    ~CopyPool() {
        {
            std::lock_guard<std::mutex> lk(m_);
            stop_ = true;
        }
        cv_.notify_all();
        for (auto& t : threads_) t.join();
    }
    CopyPool(const CopyPool&) = delete;
    CopyPool& operator=(const CopyPool&) = delete;
    unsigned Threads() const {
        if (serial_until_ && Now100ns() < serial_until_) return 1;
        return static_cast<unsigned>(threads_.size()) + 1;
    }

    // Runs fn(part) for every part in [0, parts) on the workers and the calling thread.
    void For(int parts, const std::function<void(int)>& fn) {
        if (parts <= 1 || threads_.empty()) {
            for (int p = 0; p < parts; ++p) fn(p);
            return;
        }
        {
            std::lock_guard<std::mutex> lk(m_);
            fn_ = &fn;
            parts_ = parts;
            next_ = 0;
            pending_ = parts;
            ++epoch_;
        }
        const auto started = Now100ns();
        cv_.notify_all();
        Work();
        std::unique_lock<std::mutex> lk(m_);
        done_.wait(lk, [this] { return pending_ == 0; });
        fn_ = nullptr;
        // The render thread owns the pool. After a scheduling stall avoid fan-out
        // for two seconds, then allow another probe without altering image size.
        const auto finished = Now100ns();
        serial_until_ = finished - started > 50'000 ? finished + 20'000'000 : 0;
    }

private:
    void Work() {
        for (;;) {
            const std::function<void(int)>* fn;
            int p;
            {
                std::lock_guard<std::mutex> lk(m_);
                if (!fn_ || next_ >= parts_) return;
                fn = fn_;
                p = next_++;
            }
            (*fn)(p);
            std::lock_guard<std::mutex> lk(m_);
            if (--pending_ == 0) done_.notify_all();
        }
    }
    void Run() {
        uint64_t seen = 0;
        for (;;) {
            {
                std::unique_lock<std::mutex> lk(m_);
                cv_.wait(lk, [&] { return stop_ || epoch_ != seen; });
                if (stop_) return;
                seen = epoch_;
            }
            Work();
        }
    }
    std::vector<std::thread> threads_;
    std::mutex m_;
    std::condition_variable cv_, done_;
    const std::function<void(int)>* fn_ = nullptr;
    int parts_ = 0, next_ = 0, pending_ = 0;
    uint64_t epoch_ = 0;
    bool stop_ = false;
    int64_t serial_until_ = 0;
};

constexpr size_t kParallelCopyMin = 1u << 20; // below 1 MB a single thread is faster

void ParallelCopyRows(CopyPool& pool, uint8_t* dst, size_t dst_pitch, const uint8_t* src, size_t src_pitch, size_t row_bytes, int rows) {
    const size_t total = row_bytes * static_cast<size_t>(rows);
    const int parts = std::min<int>(static_cast<int>(pool.Threads()), static_cast<int>(total / kParallelCopyMin));
    if (parts <= 1) {
        CopyRows(dst, dst_pitch, src, src_pitch, row_bytes, rows);
        return;
    }
    pool.For(parts, [&](int p) {
        const int r0 = rows * p / parts, r1 = rows * (p + 1) / parts;
        CopyRows(dst + dst_pitch * r0, dst_pitch, src + src_pitch * r0, src_pitch, row_bytes, r1 - r0);
    });
}

HRESULT Compile(const char* src, size_t len, const char* entry, const char* target, ComPtr<ID3DBlob>& out) {
    ComPtr<ID3DBlob> errors;
    const HRESULT hr = D3DCompile(src, len, "lancamera_compositor", nullptr, nullptr, entry, target,
        D3DCOMPILE_OPTIMIZATION_LEVEL3 | D3DCOMPILE_WARNINGS_ARE_ERRORS, 0, &out, &errors);
    if (FAILED(hr)) {
        if (errors) {
            std::wstring msg = L"compositor shader compile failed: ";
            const char* e = static_cast<const char*>(errors->GetBufferPointer());
            for (size_t i = 0; i < errors->GetBufferSize() && e[i] && msg.size() < 400; ++i) msg += static_cast<wchar_t>(e[i]);
            SetLastErrorMessage(L"%s", msg.c_str());
        } else {
            Fail(hr, L"compositor shader compile failed");
        }
    }
    return hr;
}

} // namespace

// Input slot as set by set_input. gen changes only when a different image is set
// (other frame pointer or other sequence), so re-setting the same frame costs no upload.
struct InputSlot {
    FrameRef frame;
    int64_t seq = 0;
    uint64_t gen = 0;
};

struct lcm_compositor {
    // Input slots (input_mutex). Swapped by set_input, snapshotted by render.
    std::mutex input_mutex;
    InputSlot inputs[LCM_MAX_INPUT_SLOTS];
    uint64_t next_gen = 0;

    // Everything below is owned by the rendering side (render_mutex).
    std::mutex render_mutex;
    FrameRef last_output;
    bool force_warp = false;
    UploadMode requested_mode = UploadMode::DynamicNv12;
    UploadMode mode = UploadMode::DynamicNv12;
    bool gpu_ready = false;
    D3DDevice d3d;
    ComPtr<ID3D11VertexShader> vs_layer;
    ComPtr<ID3D11PixelShader> ps_layer, ps_placeholder;
    ComPtr<ID3D11ComputeShader> cs_y, cs_uv, cs_bgra;
    ComPtr<ID3D11Buffer> cb_layer, cb_out;
    ComPtr<ID3D11SamplerState> sam_linear, sam_tri;
    ComPtr<ID3D11BlendState> blend_alpha;
    ComPtr<ID3D11RasterizerState> raster;
    SlotGpu slots[LCM_MAX_INPUT_SLOTS];
    std::vector<Targets> targets;
    uint64_t use_counter = 0;
    int64_t nv12_renders = 0;

    std::mutex info_mutex;
    lcm_compositor_info info{};

    CopyPool pool{std::clamp(std::thread::hardware_concurrency() / 4u, 1u, 3u)};

    void ResetGpu() {
        for (auto& s : slots) s = SlotGpu{};
        targets.clear();
        vs_layer.Reset();
        ps_layer.Reset(); ps_placeholder.Reset(); cs_y.Reset(); cs_uv.Reset(); cs_bgra.Reset();
        cb_layer.Reset(); cb_out.Reset(); sam_linear.Reset(); sam_tri.Reset(); blend_alpha.Reset(); raster.Reset();
        if (d3d.context) {
            d3d.context->ClearState();
            d3d.context->Flush();
        }
        d3d = D3DDevice{};
        gpu_ready = false;
    }

    HRESULT InitGpu();
    HRESULT EnsureSlotTexture(SlotGpu& s, int32_t w, int32_t h);
    HRESULT Upload(SlotGpu& s, const Frame* f);
    HRESULT EnsurePlaceholder(int slot);
    HRESULT GetTargets(int32_t w, int32_t h, Targets*& out);
    HRESULT DrawScene(const lcm_scene_desc& scene, RtPair& rt, int32_t W, int32_t H, const FrameRef* snap);
    HRESULT RenderOnce(const lcm_scene_desc* a, const lcm_scene_desc* b, float mix, int32_t w, int32_t h,
        Frame* out_frame, uint8_t* dst, int32_t dst_stride, int64_t* oldest, uint32_t* flags);
    HRESULT Render(const lcm_scene_desc* a, const lcm_scene_desc* b, float mix, int32_t w, int32_t h,
        Frame* out_frame, uint8_t* dst, int32_t dst_stride);
};

HRESULT lcm_compositor::InitGpu() {
    HRESULT hr = CreateCompositorDevice(force_warp, d3d);
    if (FAILED(hr)) return Fail(hr, L"compositor: D3D11 device creation failed");
    ID3D11Device* dev = d3d.device.Get();

    mode = requested_mode;
    if (mode != UploadMode::Planar) {
        UINT support = 0;
        if (FAILED(dev->CheckFormatSupport(DXGI_FORMAT_NV12, &support)) || !(support & D3D11_FORMAT_SUPPORT_TEXTURE2D) ||
            !(support & D3D11_FORMAT_SUPPORT_SHADER_SAMPLE))
            mode = UploadMode::Planar;
    }

    ComPtr<ID3DBlob> blob;
    const size_t layer_len = sizeof(kLayerShaders) - 1;
    const size_t out_len = sizeof(kOutputShaders) - 1;
    if (FAILED(hr = Compile(kLayerShaders, layer_len, "VSLayer", "vs_5_0", blob))) return hr;
    if (FAILED(hr = dev->CreateVertexShader(blob->GetBufferPointer(), blob->GetBufferSize(), nullptr, &vs_layer))) return Fail(hr, L"compositor: CreateVertexShader");
    if (FAILED(hr = Compile(kLayerShaders, layer_len, "PSLayer", "ps_5_0", blob))) return hr;
    if (FAILED(hr = dev->CreatePixelShader(blob->GetBufferPointer(), blob->GetBufferSize(), nullptr, &ps_layer))) return Fail(hr, L"compositor: CreatePixelShader");
    if (FAILED(hr = Compile(kLayerShaders, layer_len, "PSPlaceholder", "ps_5_0", blob))) return hr;
    if (FAILED(hr = dev->CreatePixelShader(blob->GetBufferPointer(), blob->GetBufferSize(), nullptr, &ps_placeholder))) return Fail(hr, L"compositor: CreatePixelShader");
    if (FAILED(hr = Compile(kOutputShaders, out_len, "CSY", "cs_5_0", blob))) return hr;
    if (FAILED(hr = dev->CreateComputeShader(blob->GetBufferPointer(), blob->GetBufferSize(), nullptr, &cs_y))) return Fail(hr, L"compositor: CreateComputeShader");
    if (FAILED(hr = Compile(kOutputShaders, out_len, "CSUV", "cs_5_0", blob))) return hr;
    if (FAILED(hr = dev->CreateComputeShader(blob->GetBufferPointer(), blob->GetBufferSize(), nullptr, &cs_uv))) return Fail(hr, L"compositor: CreateComputeShader");
    if (FAILED(hr = Compile(kOutputShaders, out_len, "CSBGRA", "cs_5_0", blob))) return hr;
    if (FAILED(hr = dev->CreateComputeShader(blob->GetBufferPointer(), blob->GetBufferSize(), nullptr, &cs_bgra))) return Fail(hr, L"compositor: CreateComputeShader");

    D3D11_BUFFER_DESC bd{};
    bd.Usage = D3D11_USAGE_DYNAMIC;
    bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    bd.ByteWidth = sizeof(LayerCB);
    if (FAILED(hr = dev->CreateBuffer(&bd, nullptr, &cb_layer))) return Fail(hr, L"compositor: CreateBuffer");
    bd.ByteWidth = sizeof(OutCB);
    if (FAILED(hr = dev->CreateBuffer(&bd, nullptr, &cb_out))) return Fail(hr, L"compositor: CreateBuffer");

    D3D11_SAMPLER_DESC sd{};
    sd.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
    sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sd.ComparisonFunc = D3D11_COMPARISON_NEVER;
    sd.MaxLOD = 0;
    if (FAILED(hr = dev->CreateSamplerState(&sd, &sam_linear))) return Fail(hr, L"compositor: CreateSamplerState");
    sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    sd.MaxLOD = D3D11_FLOAT32_MAX;
    if (FAILED(hr = dev->CreateSamplerState(&sd, &sam_tri))) return Fail(hr, L"compositor: CreateSamplerState");

    D3D11_BLEND_DESC blend{};
    auto& rt = blend.RenderTarget[0];
    rt.BlendEnable = TRUE;
    rt.SrcBlend = D3D11_BLEND_SRC_ALPHA;
    rt.DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
    rt.BlendOp = D3D11_BLEND_OP_ADD;
    rt.SrcBlendAlpha = D3D11_BLEND_ONE;
    rt.DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
    rt.BlendOpAlpha = D3D11_BLEND_OP_ADD;
    rt.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    if (FAILED(hr = dev->CreateBlendState(&blend, &blend_alpha))) return Fail(hr, L"compositor: CreateBlendState");

    D3D11_RASTERIZER_DESC rd{};
    rd.FillMode = D3D11_FILL_SOLID;
    rd.CullMode = D3D11_CULL_NONE;
    rd.DepthClipEnable = TRUE;
    if (FAILED(hr = dev->CreateRasterizerState(&rd, &raster))) return Fail(hr, L"compositor: CreateRasterizerState");

    gpu_ready = true;
    std::lock_guard<std::mutex> lk(info_mutex);
    info.is_hardware = d3d.is_hardware ? 1 : 0;
    wcsncpy_s(info.adapter, d3d.adapter.c_str(), _TRUNCATE);
    return S_OK;
}

HRESULT lcm_compositor::EnsureSlotTexture(SlotGpu& s, int32_t w, int32_t h) {
    if (s.tex && s.w == w && s.h == h) return S_OK;
    s.tex.Reset(); s.tex_uv.Reset(); s.staging[0].Reset(); s.staging[1].Reset(); s.srv_y.Reset(); s.srv_uv.Reset();
    s.uploaded_gen = 0;
    s.w = s.h = 0;
    ID3D11Device* dev = d3d.device.Get();
    HRESULT hr = S_OK;
    D3D11_TEXTURE2D_DESC td{};
    td.Width = static_cast<UINT>(w);
    td.Height = static_cast<UINT>(h);
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.SampleDesc.Count = 1;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    if (mode == UploadMode::Planar) {
        td.Format = DXGI_FORMAT_R8_UNORM;
        td.Usage = D3D11_USAGE_DEFAULT;
        if (FAILED(hr = dev->CreateTexture2D(&td, nullptr, &s.tex))) return Fail(hr, L"compositor: input Y texture");
        td.Format = DXGI_FORMAT_R8G8_UNORM;
        td.Width /= 2;
        td.Height /= 2;
        if (FAILED(hr = dev->CreateTexture2D(&td, nullptr, &s.tex_uv))) return Fail(hr, L"compositor: input UV texture");
        if (FAILED(hr = dev->CreateShaderResourceView(s.tex.Get(), nullptr, &s.srv_y))) return Fail(hr, L"compositor: input SRV");
        if (FAILED(hr = dev->CreateShaderResourceView(s.tex_uv.Get(), nullptr, &s.srv_uv))) return Fail(hr, L"compositor: input SRV");
    } else {
        td.Format = DXGI_FORMAT_NV12;
        if (mode == UploadMode::DynamicNv12) {
            td.Usage = D3D11_USAGE_DYNAMIC;
            td.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        } else {
            td.Usage = D3D11_USAGE_DEFAULT;
        }
        hr = dev->CreateTexture2D(&td, nullptr, &s.tex);
        if (FAILED(hr) && mode == UploadMode::DynamicNv12) {
            mode = UploadMode::UpdateNv12; // driver refuses dynamic NV12: fall back for all slots
            for (auto& o : slots) { o.tex.Reset(); o.uploaded_gen = 0; o.w = o.h = 0; }
            return EnsureSlotTexture(s, w, h);
        }
        if (FAILED(hr)) return Fail(hr, L"compositor: input NV12 texture");
        if (mode == UploadMode::StagingNv12) {
            D3D11_TEXTURE2D_DESC st = td;
            st.Usage = D3D11_USAGE_STAGING;
            st.BindFlags = 0;
            st.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
            for (auto& stg : s.staging)
                if (FAILED(hr = dev->CreateTexture2D(&st, nullptr, &stg))) return Fail(hr, L"compositor: input staging texture");
        }
        D3D11_SHADER_RESOURCE_VIEW_DESC vd{};
        vd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        vd.Texture2D.MipLevels = 1;
        vd.Format = DXGI_FORMAT_R8_UNORM;
        if (FAILED(hr = dev->CreateShaderResourceView(s.tex.Get(), &vd, &s.srv_y))) return Fail(hr, L"compositor: NV12 luma SRV");
        vd.Format = DXGI_FORMAT_R8G8_UNORM;
        if (FAILED(hr = dev->CreateShaderResourceView(s.tex.Get(), &vd, &s.srv_uv))) return Fail(hr, L"compositor: NV12 chroma SRV");
    }
    s.w = w;
    s.h = h;
    return S_OK;
}

HRESULT lcm_compositor::Upload(SlotGpu& s, const Frame* f) {
    HRESULT hr = EnsureSlotTexture(s, f->width, f->height);
    if (FAILED(hr)) return hr;
    ID3D11DeviceContext* ctx = d3d.context.Get();
    const size_t pitch = static_cast<size_t>(f->stride);
    switch (mode) {
    case UploadMode::UpdateNv12:
        // For planar formats UpdateSubresource takes both planes from one buffer: the UV plane
        // follows the Y plane at SrcRowPitch * height, which is exactly the lcm::Frame layout.
        ctx->UpdateSubresource(s.tex.Get(), 0, nullptr, f->memory, f->stride, static_cast<UINT>(pitch * f->height * 3 / 2));
        break;
    case UploadMode::Planar:
        ctx->UpdateSubresource(s.tex.Get(), 0, nullptr, f->Y(), f->stride, 0);
        ctx->UpdateSubresource(s.tex_uv.Get(), 0, nullptr, f->UV(), f->stride, 0);
        break;
    case UploadMode::DynamicNv12:
    case UploadMode::StagingNv12: {
        ID3D11Texture2D* target = mode == UploadMode::DynamicNv12 ? s.tex.Get() : s.staging[s.staging_next].Get();
        D3D11_MAPPED_SUBRESOURCE m{};
        hr = ctx->Map(target, 0, mode == UploadMode::DynamicNv12 ? D3D11_MAP_WRITE_DISCARD : D3D11_MAP_WRITE, 0, &m);
        if (FAILED(hr)) return Fail(hr, L"compositor: map input texture");
        auto* base = static_cast<uint8_t*>(m.pData);
        ParallelCopyRows(pool, base, m.RowPitch, f->Y(), pitch, static_cast<size_t>(f->width), f->height);
        ParallelCopyRows(pool, base + static_cast<size_t>(m.RowPitch) * f->height, m.RowPitch, f->UV(), pitch, static_cast<size_t>(f->width), f->height / 2);
        ctx->Unmap(target, 0);
        if (mode == UploadMode::StagingNv12) {
            ctx->CopyResource(s.tex.Get(), target);
            s.staging_next ^= 1;
        }
        break;
    }
    }
    return S_OK;
}

HRESULT lcm_compositor::EnsurePlaceholder(int slot) {
    SlotGpu& s = slots[slot];
    if (s.ph_srv) return S_OK;
    std::vector<uint8_t> bgra;
    DrawPlaceholderBgra(slot, kPlaceholderW, kPlaceholderH, bgra); // falls back to plain grey on GDI failure
    D3D11_TEXTURE2D_DESC td{};
    td.Width = kPlaceholderW;
    td.Height = kPlaceholderH;
    td.MipLevels = 0; // full chain: trilinear filtering keeps the text clean in small monitors
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    td.MiscFlags = D3D11_RESOURCE_MISC_GENERATE_MIPS;
    HRESULT hr = d3d.device->CreateTexture2D(&td, nullptr, &s.ph_tex);
    if (FAILED(hr)) return Fail(hr, L"compositor: placeholder texture");
    if (FAILED(hr = d3d.device->CreateShaderResourceView(s.ph_tex.Get(), nullptr, &s.ph_srv))) return Fail(hr, L"compositor: placeholder SRV");
    d3d.context->UpdateSubresource(s.ph_tex.Get(), 0, nullptr, bgra.data(), kPlaceholderW * 4, 0);
    d3d.context->GenerateMips(s.ph_srv.Get());
    return S_OK;
}

static HRESULT MakeRt(ID3D11Device* dev, int32_t w, int32_t h, DXGI_FORMAT fmt, bool srv, RtPair& out) {
    D3D11_TEXTURE2D_DESC td{};
    td.Width = static_cast<UINT>(w);
    td.Height = static_cast<UINT>(h);
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = fmt;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET | (srv ? D3D11_BIND_SHADER_RESOURCE : 0);
    HRESULT hr = dev->CreateTexture2D(&td, nullptr, &out.tex);
    if (FAILED(hr)) return hr;
    if (FAILED(hr = dev->CreateRenderTargetView(out.tex.Get(), nullptr, &out.rtv))) return hr;
    if (srv && FAILED(hr = dev->CreateShaderResourceView(out.tex.Get(), nullptr, &out.srv))) return hr;
    return S_OK;
}

static HRESULT MakeReadback(ID3D11Device* dev, uint32_t bytes, Readback& out) {
    out = Readback{};
    D3D11_BUFFER_DESC bd{};
    bd.ByteWidth = bytes;
    bd.Usage = D3D11_USAGE_DEFAULT;
    bd.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
    bd.MiscFlags = D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS;
    HRESULT hr = dev->CreateBuffer(&bd, nullptr, &out.buf);
    if (FAILED(hr)) return hr;
    D3D11_UNORDERED_ACCESS_VIEW_DESC ud{};
    ud.Format = DXGI_FORMAT_R32_TYPELESS;
    ud.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
    ud.Buffer.NumElements = bytes / 4;
    ud.Buffer.Flags = D3D11_BUFFER_UAV_FLAG_RAW;
    if (FAILED(hr = dev->CreateUnorderedAccessView(out.buf.Get(), &ud, &out.uav))) return hr;
    bd.Usage = D3D11_USAGE_STAGING;
    bd.BindFlags = 0;
    bd.MiscFlags = 0;
    bd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    if (FAILED(hr = dev->CreateBuffer(&bd, nullptr, &out.staging))) return hr;
    out.bytes = bytes;
    return S_OK;
}

HRESULT lcm_compositor::GetTargets(int32_t w, int32_t h, Targets*& out) {
    for (auto& t : targets) {
        if (t.w == w && t.h == h) {
            t.last_use = ++use_counter;
            out = &t;
            return S_OK;
        }
    }
    if (targets.size() >= kMaxTargetSets) {
        auto lru = std::min_element(targets.begin(), targets.end(), [](const Targets& x, const Targets& y) { return x.last_use < y.last_use; });
        targets.erase(lru);
    }
    Targets t;
    t.w = w;
    t.h = h;
    t.last_use = ++use_counter;
    ID3D11Device* dev = d3d.device.Get();
    HRESULT hr = S_OK;
    for (auto& s : t.scene)
        if (FAILED(hr = MakeRt(dev, w, h, DXGI_FORMAT_R10G10B10A2_UNORM, true, s))) return Fail(hr, L"compositor: scene render target");
    targets.push_back(std::move(t));
    out = &targets.back();
    return S_OK;
}

HRESULT lcm_compositor::DrawScene(const lcm_scene_desc& scene, RtPair& rt, int32_t W, int32_t H, const FrameRef* snap) {
    ID3D11DeviceContext* ctx = d3d.context.Get();
    ctx->OMSetRenderTargets(1, rt.rtv.GetAddressOf(), nullptr);
    D3D11_VIEWPORT vp{0, 0, static_cast<float>(W), static_cast<float>(H), 0, 1};
    ctx->RSSetViewports(1, &vp);
    ctx->RSSetState(raster.Get());
    const uint32_t bg = scene.background_bgra;
    const float clear[4] = {((bg >> 16) & 0xFF) / 255.0f, ((bg >> 8) & 0xFF) / 255.0f, (bg & 0xFF) / 255.0f, 1.0f};
    ctx->ClearRenderTargetView(rt.rtv.Get(), clear);
    ctx->IASetInputLayout(nullptr);
    ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    ctx->VSSetShader(vs_layer.Get(), nullptr, 0);
    ctx->VSSetConstantBuffers(0, 1, cb_layer.GetAddressOf());
    ctx->PSSetConstantBuffers(0, 1, cb_layer.GetAddressOf());
    ID3D11SamplerState* samplers[2] = {sam_linear.Get(), sam_tri.Get()};
    ctx->PSSetSamplers(0, 2, samplers);
    const float blend_factor[4] = {0, 0, 0, 0};
    ctx->OMSetBlendState(blend_alpha.Get(), blend_factor, 0xFFFFFFFF);

    const float border_px = static_cast<float>(std::max<long>(2, std::lround(H / 270.0)));
    for (int i = 0; i < scene.layer_count; ++i) {
        const lcm_layer& l = scene.layers[i];
        LayerCB cb{};
        if (!DestPixels(l, W, H, cb.dest_px)) continue;
        const int slot = l.input_slot;
        const Frame* f = snap[slot].Get();
        const float sx = std::clamp(l.source.x, 0.0f, 1.0f), sy = std::clamp(l.source.y, 0.0f, 1.0f);
        const float sw = std::min(l.source.w, 1.0f - sx), sh = std::min(l.source.h, 1.0f - sy);
        cb.src_rect[0] = sx; cb.src_rect[1] = sy; cb.src_rect[2] = sw; cb.src_rect[3] = sh;
        cb.rt_size[0] = static_cast<float>(W); cb.rt_size[1] = static_cast<float>(H);
        cb.rt_size[2] = 1.0f / W; cb.rt_size[3] = 1.0f / H;
        const float hue = l.adjust.hue_degrees * 3.14159265358979f / 180.0f;
        cb.adj0[0] = l.adjust.brightness; cb.adj0[1] = l.adjust.contrast; cb.adj0[2] = l.adjust.saturation; cb.adj0[3] = 1.0f / l.adjust.gamma;
        cb.adj1[0] = std::cos(hue); cb.adj1[1] = std::sin(hue); cb.adj1[2] = l.opacity;
        cb.adj1[3] = (l.flags & LCM_LAYER_FLAG_BORDER) ? border_px : 0.0f;
        cb.border_color[0] = cb.border_color[1] = cb.border_color[2] = 0.92f; cb.border_color[3] = 1.0f;
        if (f) {
            // Box-filtered multi-tap sampling: each bilinear tap averages ~2 texels, so
            // ceil(ratio / 2) taps per axis cover the whole footprint of one output pixel.
            const double rx = sw * f->width / cb.dest_px[2], ry = sh * f->height / cb.dest_px[3];
            const int nx = std::clamp(static_cast<int>(std::ceil(rx / 2.0 - 1e-3)), 1, kMaxTaps);
            const int ny = std::clamp(static_cast<int>(std::ceil(ry / 2.0 - 1e-3)), 1, kMaxTaps);
            cb.taps[0] = static_cast<float>(nx); cb.taps[1] = static_cast<float>(ny);
            cb.taps[2] = static_cast<float>(sw / cb.dest_px[2] / nx); cb.taps[3] = static_cast<float>(sh / cb.dest_px[3] / ny);
            cb.src_size[0] = static_cast<float>(f->width); cb.src_size[1] = static_cast<float>(f->height);
            cb.src_size[2] = rx >= 2.0 ? 1.0f : 0.0f; cb.src_size[3] = ry >= 2.0 ? 1.0f : 0.0f;
        }
        D3D11_MAPPED_SUBRESOURCE m{};
        HRESULT hr = ctx->Map(cb_layer.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &m);
        if (FAILED(hr)) return Fail(hr, L"compositor: map constant buffer");
        std::memcpy(m.pData, &cb, sizeof(cb));
        ctx->Unmap(cb_layer.Get(), 0);
        if (f) {
            ID3D11ShaderResourceView* srvs[2] = {slots[slot].srv_y.Get(), slots[slot].srv_uv.Get()};
            ctx->PSSetShaderResources(0, 2, srvs);
            ctx->PSSetShader(ps_layer.Get(), nullptr, 0);
        } else {
            if (FAILED(hr = EnsurePlaceholder(slot))) return hr;
            ctx->PSSetShaderResources(2, 1, slots[slot].ph_srv.GetAddressOf());
            ctx->PSSetShader(ps_placeholder.Get(), nullptr, 0);
        }
        ctx->Draw(4, 0);
    }
    ID3D11ShaderResourceView* none[3] = {};
    ctx->PSSetShaderResources(0, 3, none);
    return S_OK;
}

HRESULT lcm_compositor::RenderOnce(const lcm_scene_desc* a, const lcm_scene_desc* b, float mix, int32_t w, int32_t h,
    Frame* out_frame, uint8_t* dst, int32_t dst_stride, int64_t* oldest, uint32_t* flags) {
    HRESULT hr = S_OK;
    if (!gpu_ready && FAILED(hr = InitGpu())) return hr;
    ID3D11DeviceContext* ctx = d3d.context.Get();

    // Scenes actually visible in this output.
    const lcm_scene_desc* scenes[2] = {nullptr, nullptr};
    float final_mix = 0.0f;
    if (mix <= 0.0f || !b) scenes[0] = a;
    else if (mix >= 1.0f) scenes[0] = b;
    else { scenes[0] = a; scenes[1] = b; final_mix = mix; }

    uint32_t used = 0;
    for (const lcm_scene_desc* s : scenes) {
        if (!s) continue;
        for (int i = 0; i < s->layer_count; ++i) {
            float px[4];
            if (DestPixels(s->layers[i], w, h, px)) used |= 1u << s->layers[i].input_slot;
        }
    }

    // Snapshot the used slots (reference copies under a short lock). A missing slot is drawn as
    // the placeholder: its texture, which may still hold the last image, is never sampled.
    FrameRef snap[LCM_MAX_INPUT_SLOTS];
    uint64_t gen[LCM_MAX_INPUT_SLOTS] = {};
    {
        std::lock_guard<std::mutex> lk(input_mutex);
        for (int i = 0; i < LCM_MAX_INPUT_SLOTS; ++i)
            if (used & (1u << i)) { snap[i] = inputs[i].frame; gen[i] = inputs[i].gen; }
    }
    for (int i = 0; i < LCM_MAX_INPUT_SLOTS; ++i) {
        if (!snap[i]) continue;
        SlotGpu& s = slots[i];
        if (s.uploaded_gen == gen[i] && s.w == snap[i]->width && s.h == snap[i]->height) continue;
        s.uploaded_gen = 0;
        if (FAILED(hr = Upload(s, snap[i].Get()))) return hr;
        s.uploaded_gen = gen[i];
    }

    // Provenance / latency metadata of the visible inputs.
    int64_t old = INT64_MAX;
    uint32_t fl = LCM_FRAME_FLAG_COMPOSITED;
    for (const lcm_scene_desc* s : scenes) {
        if (!s) continue;
        for (int i = 0; i < s->layer_count; ++i) {
            float px[4];
            if (!DestPixels(s->layers[i], w, h, px)) continue;
            const Frame* f = snap[s->layers[i].input_slot].Get();
            if (!f) { fl |= LCM_FRAME_FLAG_PLACEHOLDER; continue; }
            fl |= f->flags & (LCM_FRAME_STICKY_MASK | LCM_FRAME_FLAG_PLACEHOLDER);
            if (f->capture_100ns > 0) old = std::min(old, f->capture_100ns);
        }
    }
    *oldest = old == INT64_MAX ? Now100ns() : old;
    *flags = fl;

    Targets* t = nullptr;
    if (FAILED(hr = GetTargets(w, h, t))) return hr;
    for (int i = 0; i < 2; ++i)
        if (scenes[i] && FAILED(hr = DrawScene(*scenes[i], t->scene[i], w, h, snap))) return hr;

    // Output conversion (compute) into a buffer with the destination layout.
    ID3D11Device* dev = d3d.device.Get();
    const uint32_t pitch = out_frame ? static_cast<uint32_t>(out_frame->stride) : static_cast<uint32_t>(w) * 4;
    const uint32_t bytes = out_frame ? pitch * static_cast<uint32_t>(h) * 3 / 2 : pitch * static_cast<uint32_t>(h);
    Readback& rb = out_frame ? t->nv12 : t->bgra;
    if (rb.bytes != bytes && FAILED(hr = MakeReadback(dev, bytes, rb))) {
        rb = Readback{};
        return Fail(hr, L"compositor: output buffer");
    }
    OutCB ocb{{final_mix, 0.0f, 1.0f / w, 1.0f / h}, {static_cast<uint32_t>(w), static_cast<uint32_t>(h), pitch, pitch * static_cast<uint32_t>(h)}};
    D3D11_MAPPED_SUBRESOURCE m{};
    if (FAILED(hr = ctx->Map(cb_out.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &m))) return Fail(hr, L"compositor: map constant buffer");
    std::memcpy(m.pData, &ocb, sizeof(ocb));
    ctx->Unmap(cb_out.Get(), 0);
    ctx->OMSetRenderTargets(0, nullptr, nullptr); // scene targets become shader inputs
    ID3D11ShaderResourceView* srvs[2] = {t->scene[0].srv.Get(), scenes[1] ? t->scene[1].srv.Get() : t->scene[0].srv.Get()};
    ctx->CSSetShaderResources(0, 2, srvs);
    ctx->CSSetConstantBuffers(0, 1, cb_out.GetAddressOf());
    ctx->CSSetSamplers(0, 1, sam_linear.GetAddressOf());
    ctx->CSSetUnorderedAccessViews(0, 1, rb.uav.GetAddressOf(), nullptr);
    const UINT gx = (pitch / 4 + 15) / 16;
    if (out_frame) {
        ctx->CSSetShader(cs_y.Get(), nullptr, 0);
        ctx->Dispatch(gx, (static_cast<UINT>(h) + 7) / 8, 1);
        ctx->CSSetShader(cs_uv.Get(), nullptr, 0);
        ctx->Dispatch(gx, (static_cast<UINT>(h) / 2 + 7) / 8, 1);
    } else {
        ctx->CSSetShader(cs_bgra.Get(), nullptr, 0);
        ctx->Dispatch((static_cast<UINT>(w) + 15) / 16, (static_cast<UINT>(h) + 7) / 8, 1);
    }
    ID3D11ShaderResourceView* no_srv[2] = {};
    ID3D11UnorderedAccessView* no_uav = nullptr;
    ctx->CSSetShaderResources(0, 2, no_srv);
    ctx->CSSetUnorderedAccessViews(0, 1, &no_uav, nullptr);
    ctx->CopyResource(rb.staging.Get(), rb.buf.Get());

    // Synchronous readback (no added frame of latency).
    if (FAILED(hr = ctx->Map(rb.staging.Get(), 0, D3D11_MAP_READ, 0, &m))) return Fail(hr, L"compositor: map readback");
    if (out_frame) ParallelCopyRows(pool, out_frame->memory, pitch, static_cast<const uint8_t*>(m.pData), pitch, pitch, h * 3 / 2);
    else ParallelCopyRows(pool, dst, static_cast<size_t>(dst_stride), static_cast<const uint8_t*>(m.pData), pitch, static_cast<size_t>(w) * 4, h);
    ctx->Unmap(rb.staging.Get(), 0);
    return S_OK;
}

HRESULT lcm_compositor::Render(const lcm_scene_desc* a, const lcm_scene_desc* b, float mix, int32_t w, int32_t h,
    Frame* out_frame, uint8_t* dst, int32_t dst_stride) {
    std::lock_guard<std::mutex> lk(render_mutex);
    LARGE_INTEGER f, t0, t1;
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&t0);
    int64_t oldest = 0;
    uint32_t flags = 0;
    HRESULT hr = RenderOnce(a, b, mix, w, h, out_frame, dst, dst_stride, &oldest, &flags);
    if (FAILED(hr) && gpu_ready && (IsDeviceLost(hr) || IsDeviceLost(d3d.device->GetDeviceRemovedReason()))) {
        // Device removed (driver update, TDR, adapter change): rebuild everything and retry once.
        ResetGpu();
        hr = RenderOnce(a, b, mix, w, h, out_frame, dst, dst_stride, &oldest, &flags);
    }
    if (FAILED(hr)) return hr;
    QueryPerformanceCounter(&t1);
    if (out_frame) {
        out_frame->capture_100ns = oldest;
        out_frame->sequence = ++nv12_renders;
        out_frame->origin_id = 0;
        out_frame->flags = flags;
    }
    std::lock_guard<std::mutex> ik(info_mutex);
    info.last_render_ms = static_cast<double>(t1.QuadPart - t0.QuadPart) * 1000.0 / static_cast<double>(f.QuadPart);
    return S_OK;
}

// ---------------------------------------------------------------------------
// C ABI
// ---------------------------------------------------------------------------

LCM_API lcm_result LCM_CALL lcm_compositor_create(uint32_t flags, lcm_compositor** out_compositor) {
    if (!out_compositor) return E_POINTER;
    *out_compositor = nullptr;
    auto* c = new (std::nothrow) lcm_compositor();
    if (!c) return E_OUTOFMEMORY;
    c->force_warp = (flags & LCM_COMPOSITOR_FORCE_WARP) != 0 || GetEnv(L"LCM_COMPOSITOR_FORCE_WARP") == L"1";
    c->requested_mode = ModeFromEnv();
    HRESULT hr;
    {
        std::lock_guard<std::mutex> lk(c->render_mutex);
        hr = c->InitGpu();
        if (FAILED(hr)) c->ResetGpu();
    }
    if (FAILED(hr)) {
        delete c;
        return hr;
    }
    *out_compositor = c;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_compositor_set_input(lcm_compositor* compositor, int32_t slot, lcm_frame* frame) {
    if (!compositor || slot < 0 || slot >= LCM_MAX_INPUT_SLOTS) return E_INVALIDARG;
    FrameRef incoming;
    if (frame) {
        const Frame* f = AsFrame(frame);
        if (f->width < 2 || f->height < 2 || !f->memory) return E_INVALIDARG;
        lcm_frame_addref(frame);
        incoming = FrameRef(AsFrame(frame));
    }
    const int64_t seq = frame ? AsFrame(frame)->sequence : 0;
    FrameRef previous;
    {
        std::lock_guard<std::mutex> lk(compositor->input_mutex);
        InputSlot& in = compositor->inputs[slot];
        const bool same = incoming && in.frame.Get() == incoming.Get() && in.seq == seq;
        previous = std::move(in.frame);
        in.frame = std::move(incoming);
        in.seq = seq;
        if (!same) in.gen = in.frame ? ++compositor->next_gen : 0;
    }
    return S_OK; // previous is released here, outside the lock
}

static bool ValidRenderArgs(const lcm_scene_desc* a, const lcm_scene_desc* b, float mix, int32_t width, int32_t height) {
    if (!ValidScene(a) || !InRange(mix, 0, 1)) return false;
    if (b ? !ValidScene(b) : mix != 0.0f) return false;
    return width >= 2 && height >= 2 && width <= 8192 && height <= 8192;
}

LCM_API lcm_result LCM_CALL lcm_compositor_render_nv12(lcm_compositor* compositor, const lcm_scene_desc* a,
    const lcm_scene_desc* b, float mix, int32_t width, int32_t height, lcm_frame** out_frame) {
    if (!out_frame) return E_POINTER;
    *out_frame = nullptr;
    if (!compositor || !ValidRenderArgs(a, b, mix, width, height) || (width & 1) || (height & 1)) {
        SetLastErrorMessage(L"compositor: invalid render arguments");
        return E_INVALIDARG;
    }
    Frame* f;
    {
        // A successful render overwrites the entire NV12 output. Keep one
        // allocation warm, but never recycle an image still visible to a client.
        std::lock_guard<std::mutex> lock(compositor->render_mutex);
        auto& output = compositor->last_output;
        if (!output || output->refs.load() != 1 || output->width != width || output->height != height) {
            FrameRef next(AllocFrame(width, height));
            if (!next) return E_OUTOFMEMORY;
            output = std::move(next);
        }
        f = output.Get();
        f->refs.fetch_add(1);
    }
    const HRESULT hr = compositor->Render(a, b, mix, width, height, f, nullptr, 0);
    if (FAILED(hr)) {
        lcm_frame_release(AsHandle(f));
        return hr;
    }
    *out_frame = AsHandle(f);
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_compositor_render_bgra(lcm_compositor* compositor, const lcm_scene_desc* a,
    const lcm_scene_desc* b, float mix, int32_t width, int32_t height, uint8_t* dst, int32_t dst_stride) {
    if (!compositor || !dst || !ValidRenderArgs(a, b, mix, width, height) || dst_stride < width * 4) {
        SetLastErrorMessage(L"compositor: invalid render arguments");
        return E_INVALIDARG;
    }
    return compositor->Render(a, b, mix, width, height, nullptr, dst, dst_stride);
}

LCM_API lcm_result LCM_CALL lcm_compositor_get_info(lcm_compositor* compositor, lcm_compositor_info* out_info) {
    if (!compositor || !out_info) return E_INVALIDARG;
    std::lock_guard<std::mutex> lk(compositor->info_mutex);
    *out_info = compositor->info;
    return S_OK;
}

LCM_API void LCM_CALL lcm_compositor_close(lcm_compositor* compositor) {
    if (!compositor) return;
    {
        std::lock_guard<std::mutex> lk(compositor->render_mutex);
        compositor->ResetGpu();
    }
    {
        std::lock_guard<std::mutex> lk(compositor->input_mutex);
        for (auto& in : compositor->inputs) in.frame.Reset();
    }
    delete compositor;
}
