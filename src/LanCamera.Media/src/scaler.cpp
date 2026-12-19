// NV12 scaler / cropper: D3D11 video processor on the hardware adapter, CPU fallback.
// Copyright (c) 2026 KotorinChunChun. MIT License.
#include "common.h"
#include "cap_d3d.h"
#include "cap_internal.h"
#include <d3d11_1.h>
#include <algorithm>
#include <cmath>
#include <cstring>
#include <memory>
#include <new>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace lcm::cap {
// Resources for one (input size, output size) pair. A few are cached so callers that
// alternate sizes (e.g. send 1080p + preview 360p) do not rebuild them per frame.
struct ScalerPipe {
    int32_t in_w = 0, in_h = 0, out_w = 0, out_h = 0;
    uint64_t last_used = 0;
    ComPtr<ID3D11VideoProcessorEnumerator> vp_enum;
    ComPtr<ID3D11VideoProcessor> vp;
    ComPtr<ID3D11Texture2D> upload;   // staging, CPU write
    ComPtr<ID3D11Texture2D> input;    // default, VP input
    ComPtr<ID3D11Texture2D> output;   // default, render target
    ComPtr<ID3D11Texture2D> readback; // staging, CPU read
    ComPtr<ID3D11VideoProcessorInputView> in_view;
    ComPtr<ID3D11VideoProcessorOutputView> out_view;
};
} // namespace lcm::cap

struct lcm_scaler {
    bool gpu = false;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11VideoDevice> vdev;
    ComPtr<ID3D11VideoContext> vctx;
    std::vector<std::unique_ptr<lcm::cap::ScalerPipe>> pipes;
    uint64_t tick = 0;
};

namespace lcm::cap {

static HRESULT MakeTexture(ID3D11Device* dev, int32_t w, int32_t h, D3D11_USAGE usage, UINT bind, UINT cpu, ComPtr<ID3D11Texture2D>& out) {
    D3D11_TEXTURE2D_DESC d{};
    d.Width = static_cast<UINT>(w);
    d.Height = static_cast<UINT>(h);
    d.MipLevels = 1;
    d.ArraySize = 1;
    d.Format = DXGI_FORMAT_NV12;
    d.SampleDesc.Count = 1;
    d.Usage = usage;
    d.BindFlags = bind;
    d.CPUAccessFlags = cpu;
    return dev->CreateTexture2D(&d, nullptr, &out);
}

static HRESULT BuildPipe(lcm_scaler* s, ScalerPipe* p, int32_t iw, int32_t ih, int32_t ow, int32_t oh) {
    D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};
    cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    cd.InputWidth = static_cast<UINT>(iw);
    cd.InputHeight = static_cast<UINT>(ih);
    cd.OutputWidth = static_cast<UINT>(ow);
    cd.OutputHeight = static_cast<UINT>(oh);
    cd.InputFrameRate = {30, 1};
    cd.OutputFrameRate = {30, 1};
    cd.Usage = D3D11_VIDEO_USAGE_OPTIMAL_QUALITY;
    HRESULT hr = s->vdev->CreateVideoProcessorEnumerator(&cd, &p->vp_enum);
    if (FAILED(hr)) return Fail(hr, L"CreateVideoProcessorEnumerator failed");
    UINT support = 0;
    hr = p->vp_enum->CheckVideoProcessorFormat(DXGI_FORMAT_NV12, &support);
    if (FAILED(hr)) return hr;
    if (!(support & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT) || !(support & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT))
        return Fail(E_NOTIMPL, L"NV12 not supported by the video processor");
    hr = s->vdev->CreateVideoProcessor(p->vp_enum.Get(), 0, &p->vp);
    if (FAILED(hr)) return Fail(hr, L"CreateVideoProcessor failed");

    {
        if (FAILED(hr = MakeTexture(s->device.Get(), iw, ih, D3D11_USAGE_STAGING, 0, D3D11_CPU_ACCESS_WRITE, p->upload))) return Fail(hr, L"upload texture");
        if (FAILED(hr = MakeTexture(s->device.Get(), iw, ih, D3D11_USAGE_DEFAULT, D3D11_BIND_RENDER_TARGET, 0, p->input))) return Fail(hr, L"input texture");
    }
    {
        if (FAILED(hr = MakeTexture(s->device.Get(), ow, oh, D3D11_USAGE_DEFAULT, D3D11_BIND_RENDER_TARGET, 0, p->output))) return Fail(hr, L"output texture");
        if (FAILED(hr = MakeTexture(s->device.Get(), ow, oh, D3D11_USAGE_STAGING, 0, D3D11_CPU_ACCESS_READ, p->readback))) return Fail(hr, L"readback texture");
    }
    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
    ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
    hr = s->vdev->CreateVideoProcessorInputView(p->input.Get(), p->vp_enum.Get(), &ivd, &p->in_view);
    if (FAILED(hr)) return Fail(hr, L"CreateVideoProcessorInputView failed");
    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
    ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    hr = s->vdev->CreateVideoProcessorOutputView(p->output.Get(), p->vp_enum.Get(), &ovd, &p->out_view);
    if (FAILED(hr)) return Fail(hr, L"CreateVideoProcessorOutputView failed");

    // BT.709 limited range in and out, no driver "enhancements".
    ComPtr<ID3D11VideoContext1> vctx1;
    if (SUCCEEDED(s->vctx.As(&vctx1))) {
        vctx1->VideoProcessorSetStreamColorSpace1(p->vp.Get(), 0, DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709);
        vctx1->VideoProcessorSetOutputColorSpace1(p->vp.Get(), DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709);
    } else {
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE cs{};
        cs.YCbCr_Matrix = 1;
        cs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        s->vctx->VideoProcessorSetStreamColorSpace(p->vp.Get(), 0, &cs);
        s->vctx->VideoProcessorSetOutputColorSpace(p->vp.Get(), &cs);
    }
    s->vctx->VideoProcessorSetStreamAutoProcessingMode(p->vp.Get(), 0, FALSE);
    s->vctx->VideoProcessorSetStreamFrameFormat(p->vp.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
    s->vctx->VideoProcessorSetStreamOutputRate(p->vp.Get(), 0, D3D11_VIDEO_PROCESSOR_OUTPUT_RATE_NORMAL, FALSE, nullptr);
    p->in_w = iw;
    p->in_h = ih;
    p->out_w = ow;
    p->out_h = oh;
    return S_OK;
}

static HRESULT PrepareGpu(lcm_scaler* s, int32_t iw, int32_t ih, int32_t ow, int32_t oh, ScalerPipe** out) {
    *out = nullptr;
    for (auto& p : s->pipes)
        if (p->in_w == iw && p->in_h == ih && p->out_w == ow && p->out_h == oh) {
            p->last_used = ++s->tick;
            *out = p.get();
            return S_OK;
        }
    auto pipe = std::make_unique<ScalerPipe>();
    const HRESULT hr = BuildPipe(s, pipe.get(), iw, ih, ow, oh);
    if (FAILED(hr)) return hr;
    if (s->pipes.size() >= 4) {
        auto lru = std::min_element(s->pipes.begin(), s->pipes.end(), [](const auto& a, const auto& b) { return a->last_used < b->last_used; });
        s->pipes.erase(lru);
    }
    pipe->last_used = ++s->tick;
    *out = pipe.get();
    s->pipes.push_back(std::move(pipe));
    return S_OK;
}

static HRESULT ProcessGpu(lcm_scaler* s, const Frame* src, const lcm_rect_f* crop, Frame* dst) {
    ScalerPipe* pp = nullptr;
    HRESULT hr = PrepareGpu(s, src->width, src->height, dst->width, dst->height, &pp);
    if (FAILED(hr)) return hr;
    // Upload: NV12 staging map has the UV plane at RowPitch * Height.
    D3D11_MAPPED_SUBRESOURCE m{};
    hr = s->context->Map(pp->upload.Get(), 0, D3D11_MAP_WRITE, 0, &m);
    if (FAILED(hr)) return hr;
    auto* p = static_cast<uint8_t*>(m.pData);
    for (int32_t r = 0; r < src->height; ++r)
        memcpy(p + static_cast<size_t>(r) * m.RowPitch, src->Y() + static_cast<size_t>(r) * src->stride, static_cast<size_t>(src->width));
    uint8_t* uv = p + static_cast<size_t>(m.RowPitch) * src->height;
    for (int32_t r = 0; r < src->height / 2; ++r)
        memcpy(uv + static_cast<size_t>(r) * m.RowPitch, src->UV() + static_cast<size_t>(r) * src->stride, static_cast<size_t>(src->width));
    s->context->Unmap(pp->upload.Get(), 0);
    s->context->CopyResource(pp->input.Get(), pp->upload.Get());

    RECT src_rect{0, 0, src->width, src->height};
    if (crop) {
        const float cx = std::clamp(crop->x, 0.0f, 1.0f), cy = std::clamp(crop->y, 0.0f, 1.0f);
        const float cw = std::clamp(crop->w, 0.0f, 1.0f - cx), ch = std::clamp(crop->h, 0.0f, 1.0f - cy);
        if (cw > 0.0f && ch > 0.0f) {
            src_rect.left = static_cast<LONG>(std::lround(cx * src->width)) & ~1;
            src_rect.top = static_cast<LONG>(std::lround(cy * src->height)) & ~1;
            src_rect.right = std::max<LONG>(src_rect.left + 2, static_cast<LONG>(std::lround((cx + cw) * src->width)) & ~1);
            src_rect.bottom = std::max<LONG>(src_rect.top + 2, static_cast<LONG>(std::lround((cy + ch) * src->height)) & ~1);
            src_rect.right = std::min<LONG>(src_rect.right, src->width);
            src_rect.bottom = std::min<LONG>(src_rect.bottom, src->height);
        }
    }
    RECT dst_rect{0, 0, dst->width, dst->height};
    s->vctx->VideoProcessorSetStreamSourceRect(pp->vp.Get(), 0, TRUE, &src_rect);
    s->vctx->VideoProcessorSetStreamDestRect(pp->vp.Get(), 0, TRUE, &dst_rect);
    s->vctx->VideoProcessorSetOutputTargetRect(pp->vp.Get(), TRUE, &dst_rect);
    D3D11_VIDEO_PROCESSOR_STREAM stream{};
    stream.Enable = TRUE;
    stream.pInputSurface = pp->in_view.Get();
    hr = s->vctx->VideoProcessorBlt(pp->vp.Get(), pp->out_view.Get(), 0, 1, &stream);
    if (FAILED(hr)) return hr;
    s->context->CopyResource(pp->readback.Get(), pp->output.Get());
    hr = s->context->Map(pp->readback.Get(), 0, D3D11_MAP_READ, 0, &m);
    if (FAILED(hr)) return hr;
    p = static_cast<uint8_t*>(m.pData);
    for (int32_t r = 0; r < dst->height; ++r)
        memcpy(dst->Y() + static_cast<size_t>(r) * dst->stride, p + static_cast<size_t>(r) * m.RowPitch, static_cast<size_t>(dst->width));
    uv = p + static_cast<size_t>(m.RowPitch) * dst->height;
    for (int32_t r = 0; r < dst->height / 2; ++r)
        memcpy(dst->UV() + static_cast<size_t>(r) * dst->stride, uv + static_cast<size_t>(r) * m.RowPitch, static_cast<size_t>(dst->width));
    s->context->Unmap(pp->readback.Get(), 0);
    return S_OK;
}

static HRESULT InitGpu(lcm_scaler* s) {
    HRESULT hr = CreateHardwareDevice(s->device, s->context, nullptr);
    if (FAILED(hr)) return Fail(hr, L"no hardware D3D11 device with video support");
    if (FAILED(hr = s->device.As(&s->vdev))) return hr;
    if (FAILED(hr = s->context.As(&s->vctx))) return hr;
    // Probe with a small size so a missing NV12 path is detected up front.
    ScalerPipe probe;
    return BuildPipe(s, &probe, 64, 64, 32, 32);
}

static void ReleaseGpu(lcm_scaler* s) {
    s->pipes.clear();
    s->vctx.Reset();
    s->vdev.Reset();
    s->context.Reset();
    s->device.Reset();
    s->gpu = false;
}

} // namespace lcm::cap

using namespace lcm;

LCM_API lcm_result LCM_CALL lcm_scaler_create(uint32_t flags, lcm_scaler** out_scaler) {
    if (!out_scaler) return E_POINTER;
    *out_scaler = nullptr;
    auto* s = new (std::nothrow) lcm_scaler();
    if (!s) return E_OUTOFMEMORY;
    if (!(flags & LCM_SCALER_FLAG_FORCE_CPU)) {
        if (SUCCEEDED(cap::InitGpu(s))) s->gpu = true;
        else cap::ReleaseGpu(s);
    }
    *out_scaler = s;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_scaler_process(lcm_scaler* scaler, const lcm_frame* src, const lcm_rect_f* crop, int32_t dst_width,
                                               int32_t dst_height, lcm_frame** out_frame) {
    if (!out_frame) return E_POINTER;
    *out_frame = nullptr;
    if (!scaler || !src) return E_POINTER;
    const Frame* s = AsFrame(src);
    Frame* d = cap::AllocFrameUninit(dst_width, dst_height);
    if (!d) return Fail(E_INVALIDARG, L"invalid scaler output size");
    const bool full = !crop || (crop->x <= 0.0f && crop->y <= 0.0f && crop->w >= 1.0f && crop->h >= 1.0f);
    if (full && s->width == dst_width && s->height == dst_height) {
        memcpy(d->memory, s->memory, s->Bytes()); // identical layout (same size -> same stride)
    } else {
        bool done = false;
        if (scaler->gpu) {
            const HRESULT hr = cap::ProcessGpu(scaler, s, crop, d);
            if (SUCCEEDED(hr)) done = true;
            else if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) cap::ReleaseGpu(scaler); // permanent fallback
        }
        if (!done) {
            if (crop) Nv12ScaleCpu(s, crop->x, crop->y, crop->w, crop->h, d);
            else Nv12ScaleCpu(s, 0.0f, 0.0f, 1.0f, 1.0f, d);
        }
    }
    d->flags = 0;
    CopyMeta(s, d);
    *out_frame = AsHandle(d);
    return S_OK;
}

LCM_API int32_t LCM_CALL lcm_scaler_is_gpu(lcm_scaler* scaler) { return scaler && scaler->gpu ? 1 : 0; }

LCM_API void LCM_CALL lcm_scaler_close(lcm_scaler* scaler) {
    if (!scaler) return;
    cap::ReleaseGpu(scaler);
    delete scaler;
}
