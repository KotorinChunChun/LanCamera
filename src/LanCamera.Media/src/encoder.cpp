// H.264 encoder (Media Foundation MFT, hardware preferred). Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Threading: every call on the active MFT happens on the encoder's own worker
// thread (MTA). lcm_encoder_encode() only validates and queues the frame (at most
// kMaxPending frames wait; older ones are dropped to bound latency) and returns.
// Packets are delivered from the worker thread as soon as the MFT produces them.
// Async (hardware) MFTs: METransformNeedInput / METransformHaveOutput events are
// received via BeginGetEvent and forwarded to the worker.
//
// Bitrate changes: applied live through ICodecAPI when the MFT accepts and keeps
// the value (Microsoft software encoder). Otherwise (Intel QSV answers S_FALSE and
// keeps the old rate) a second MFT session with the new rate is built on a helper
// thread while the current session keeps encoding; the worker then swaps sessions
// (the new one starts with an IDR including SPS/PPS) and the old session is torn
// down on a helper thread, so the video does not stall.
#include "codec_d3d.h"
#include "codec_util.h"
#include <codecapi.h>
#include <mferror.h>
#include <strmif.h>
#include <wrl/implements.h>
#include <algorithm>
#include <cstring>
#include <memory>
#include <set>

using namespace lcm;
using namespace lcm::codec;
using Microsoft::WRL::ClassicCom;
using Microsoft::WRL::Make;
using Microsoft::WRL::RuntimeClass;
using Microsoft::WRL::RuntimeClassFlags;

namespace {

constexpr size_t kMaxPending = 2; // frames waiting for the MFT before the oldest is dropped

class EventCallback;

struct PendingFrame {
    FrameRef frame;
    bool force_key = false;
};

struct InflightMeta {
    LONGLONG time = 0;
    int64_t capture_100ns = 0;
    int64_t sequence = 0;
};

HRESULT SetUi4(ICodecAPI* api, const GUID& g, ULONG v) {
    VARIANT var;
    VariantInit(&var);
    var.vt = VT_UI4;
    var.ulVal = v;
    return api->SetValue(&g, &var);
}

HRESULT SetBool(ICodecAPI* api, const GUID& g, bool v) {
    VARIANT var;
    VariantInit(&var);
    var.vt = VT_BOOL;
    var.boolVal = v ? VARIANT_TRUE : VARIANT_FALSE;
    HRESULT hr = api->SetValue(&g, &var);
    if (FAILED(hr)) hr = SetUi4(api, g, v ? 1 : 0); // some MFTs expect VT_UI4
    return hr;
}

void AppendAnnexB(std::vector<uint8_t>& dst, const NalUnit& n) {
    static const uint8_t sc[4] = {0, 0, 0, 1};
    dst.insert(dst.end(), sc, sc + 4);
    dst.insert(dst.end(), n.data, n.data + n.size);
}

ULONG BufferBytes(int32_t kbps) {
    // ~0.5 s VBV: lets IDR frames be larger than P frames without long bursts.
    return static_cast<ULONG>(static_cast<int64_t>(kbps) * 1000 / 8 / 2);
}

struct Candidate {
    ComPtr<IMFActivate> activate;
    bool hw = false;
    int index = 0; // index within its enumeration (to re-create the same MFT)
    bool single_device = false; // no second GPU offers an encoder with the same CLSID
};

GUID TransformClsid(IMFActivate* act) {
    GUID g = GUID_NULL;
    act->GetGUID(MFT_TRANSFORM_CLSID_Attribute, &g);
    return g;
}

// PnP device instance ("PCI\VEN_...") MFTEnumEx sets on entries from a driver's own
// catalog. Empty for the machine-wide registration, which lists the same MFT again.
constexpr GUID kDeviceInstanceAttribute = {0x556155E0, 0x8B27, 0x44AC, {0x8D, 0xBF, 0x25, 0x47, 0xB9, 0xBD, 0x71, 0x12}};
std::wstring DeviceInstance(IMFActivate* act) {
    wchar_t* s = nullptr;
    UINT32 len = 0;
    if (FAILED(act->GetAllocatedString(kDeviceInstanceAttribute, &s, &len)) || !s) return {};
    std::wstring r(s, len);
    CoTaskMemFree(s);
    return r;
}

// Two GPUs of one vendor may share a CLSID with different driver files; CoCreateInstance
// could then load the wrong one.
bool SingleDevice(const std::vector<ComPtr<IMFActivate>>& list, const GUID& clsid) {
    if (clsid == GUID_NULL) return false;
    std::set<std::wstring> devices;
    for (auto& a : list) {
        if (TransformClsid(a.Get()) != clsid) continue;
        std::wstring d = DeviceInstance(a.Get());
        if (!d.empty()) devices.insert(std::move(d));
    }
    return devices.size() <= 1;
}

std::vector<Candidate> EnumEncoders(uint32_t flags) {
    std::vector<Candidate> out;
    std::vector<ComPtr<IMFActivate>> list;
    if (!(flags & LCM_ENC_FLAG_FORCE_SW)) {
        if (SUCCEEDED(EnumMfts(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
                MFVideoFormat_NV12, MFVideoFormat_H264, list)))
            for (size_t i = 0; i < list.size(); ++i)
                out.push_back({list[i], true, static_cast<int>(i), SingleDevice(list, TransformClsid(list[i].Get()))});
    }
    if (!(flags & LCM_ENC_FLAG_REQUIRE_HW)) {
        if (SUCCEEDED(EnumMfts(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER,
                MFVideoFormat_NV12, MFVideoFormat_H264, list)))
            for (size_t i = 0; i < list.size(); ++i) out.push_back({list[i], false, static_cast<int>(i)});
    }
    return out;
}

} // namespace

// One configured MFT instance.
struct EncSession {
    lcm_encoder* owner = nullptr;
    uint64_t id = 0; // unique per encoder; events carry it so stale ones are ignored
    ComPtr<IMFActivate> activate;
    bool hw = false;
    int enum_index = 0;
    int32_t bitrate_kbps = 0;
    ComPtr<IMFTransform> mft;
    ComPtr<ICodecAPI> api;
    ComPtr<EventCallback> events;
    CodecD3D d3d;
    bool async = false;
    bool provides_samples = false;
    DWORD out_cb_size = 0;
    int need_input = 0;
    std::deque<InflightMeta> inflight;
    std::wstring name;
    std::wstring rejected; // CODECAPI properties the MFT refused

    HRESULT Open(const Candidate& c, const lcm_encoder_config& cfg);
    HRESULT Activate(const Candidate& c);              // create the MFT + D3D manager (slow part)
    HRESULT CreateTransform(const Candidate& c, bool direct);
    HRESULT Configure(const lcm_encoder_config& cfg);          // codec settings, types, start streaming
    double activate_ms = 0;
    void ApplyCodecApi(const lcm_encoder_config& cfg, bool record);
    HRESULT SetTypes(const lcm_encoder_config& cfg);
    HRESULT Restart(const lcm_encoder_config& cfg, int32_t kbps);
    int64_t spare_since = 0;
    int32_t width = 0, height = 0, fps_num = 0, fps_den = 0; // configured format (pool key)
    void DisconnectEvents();
    void Teardown();
    bool restarted = false; // ignore ProcessOutput failures from events queued before a restart
    int32_t restart_kbps = 0;     // >0: draining before a streaming restart with this rate (async MFTs)
    int64_t restart_deadline = 0; // restart anyway if METransformDrainComplete does not arrive
    ~EncSession() { Teardown(); }
};

// Spare hardware MFTs. Activating the Intel QSV MFT (driver initialisation) takes
// ~80-200 ms. After a hardware encoder has been created, a helper thread activates
// one more instance of the same MFT (not configured, not streaming) and keeps it
// here; the next lcm_encoder_create takes it and only configures it (~30 ms), so
// reconnects are fast while every stream still starts from a fresh encoder state.
// (Re-using a previously streamed instance was measured to start the next stream
// with a much smaller IDR and ~15 dB lower PSNR for the first GOP, so stopped
// sessions are never recycled.) The pool is never destroyed (process lifetime),
// so no MF call runs during static destruction; spares idle for kSpareIdle are
// released at the next access.
namespace {
constexpr int64_t kSpareIdle100ns = 300LL * 10'000'000;
constexpr DWORD kSpareDelayMs = 500;
class SparePool {
public:
    static SparePool& Get() {
        static SparePool* p = new SparePool();
        return *p;
    }
    std::unique_ptr<EncSession> Take(int enum_index) {
        std::vector<std::unique_ptr<EncSession>> expired;
        std::unique_ptr<EncSession> found;
        {
            std::lock_guard<std::mutex> lock(m_);
            Expire(expired);
            for (auto it = items_.begin(); it != items_.end(); ++it) {
                if ((*it)->enum_index == enum_index) {
                    found = std::move(*it);
                    items_.erase(it);
                    break;
                }
            }
        }
        expired.clear(); // released outside the lock
        return found;
    }
    // Reserves the right to build a spare for enum_index (false if one exists or is being built).
    bool BeginFill(int enum_index) {
        std::lock_guard<std::mutex> lock(m_);
        if (filling_.count(enum_index)) return false;
        for (auto& it : items_)
            if (it->enum_index == enum_index) return false;
        filling_.insert(enum_index);
        return true;
    }
    void EndFill(int enum_index, std::unique_ptr<EncSession> s) {
        std::lock_guard<std::mutex> lock(m_);
        filling_.erase(enum_index);
        if (s) {
            s->spare_since = Now100ns();
            items_.push_back(std::move(s));
        }
    }
private:
    void Expire(std::vector<std::unique_ptr<EncSession>>& out) {
        const int64_t now = Now100ns();
        for (auto it = items_.begin(); it != items_.end();) {
            if (now - (*it)->spare_since > kSpareIdle100ns) {
                out.push_back(std::move(*it));
                it = items_.erase(it);
            } else {
                ++it;
            }
        }
    }
    std::mutex m_;
    std::vector<std::unique_ptr<EncSession>> items_;
    std::set<int> filling_;
};
} // namespace

struct lcm_encoder {
    lcm_encoder_config cfg{};
    lcm_packet_callback on_packet = nullptr;
    void* user = nullptr;
    Worker worker;

    // API-thread <-> worker shared
    std::mutex pending_mutex;
    std::deque<PendingFrame> pending;
    std::atomic<HRESULT> fatal{S_OK};
    std::atomic<int64_t> dropped{0};

    // Worker-thread only
    std::unique_ptr<EncSession> session;
    lcm_codec_info info{};
    LONGLONG frame_duration = 333333;
    LONGLONG next_time = 0;
    bool force_next_key = false;
    std::vector<uint8_t> param_sets; // latest SPS+PPS (Annex-B, 4-byte start codes)
    std::vector<uint8_t> out_bytes;
    std::vector<uint8_t> packet;
    std::vector<NalUnit> nals;

    // Session rebuild (bitrate change on MFTs without live support)
    bool rebuilding = false;              // worker-thread only
    std::mutex helper_mutex;
    std::vector<std::thread> helpers;     // builder / reaper threads, joined in close

    HRESULT Open();
    void Pump();
    HRESULT Feed(PendingFrame& p);
    void DrainSync();
    HRESULT ProcessOutputOnce();
    void Deliver(IMFSample* sample);
    void OnEvent(uint64_t session_id, MediaEventType type, IMFMediaEvent* ev);
    uint64_t next_session_id = 1; // worker / builder (builder ids are taken on the worker)
    void SetFatal(HRESULT hr, const wchar_t* what);
    void StartRebuild();
    HRESULT RestartForBitrate(int32_t kbps);
    void OnRebuilt(EncSession* fresh);
    void Retire(std::unique_ptr<EncSession> old);
    void SpawnHelper(std::function<void()> fn);
    void FillSpare(); // prepares a spare instance of the active hardware MFT (helper thread)
    void JoinHelpers();
};

namespace {

class EventCallback : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IMFAsyncCallback> {
public:
    EventCallback(lcm_encoder* owner, uint64_t id, IMFMediaEventGenerator* gen) : owner_(owner), id_(id), gen_(gen) {}
    HRESULT Arm() {
        std::lock_guard<std::mutex> lock(mutex_);
        if (!gen_) return MF_E_SHUTDOWN;
        return gen_->BeginGetEvent(this, nullptr);
    }
    void Disconnect() {
        std::lock_guard<std::mutex> lock(mutex_);
        owner_ = nullptr;
        gen_.Reset();
    }
    STDMETHODIMP GetParameters(DWORD*, DWORD*) override { return E_NOTIMPL; }
    STDMETHODIMP Invoke(IMFAsyncResult* result) override {
        std::lock_guard<std::mutex> lock(mutex_);
        if (!gen_) return S_OK;
        ComPtr<IMFMediaEvent> ev;
        if (FAILED(gen_->EndGetEvent(result, &ev)) || !ev) return S_OK;
        MediaEventType type = MEUnknown;
        ev->GetType(&type);
        if (!owner_) return S_OK;
        lcm_encoder* owner = owner_;
        const uint64_t id = id_;
        // On the worker the id is compared with the active session (stale events are ignored).
        owner->worker.Post([owner, id, type, ev] { owner->OnEvent(id, type, ev.Get()); });
        gen_->BeginGetEvent(this, nullptr);
        return S_OK;
    }
private:
    std::mutex mutex_;
    lcm_encoder* owner_;
    uint64_t id_;
    ComPtr<IMFMediaEventGenerator> gen_;
};

} // namespace

// ---------------------------------------------------------------------------
// EncSession
// ---------------------------------------------------------------------------
void EncSession::ApplyCodecApi(const lcm_encoder_config& cfg, bool record) {
    if (!api) return;
    const ULONG bps = static_cast<ULONG>(bitrate_kbps) * 1000u;
    const ULONG gop = static_cast<ULONG>(cfg.gop_frames);
    struct Item { const wchar_t* name; HRESULT hr; };
    Item items[] = {
        {L"AVLowLatencyMode", SetBool(api.Get(), CODECAPI_AVLowLatencyMode, true)},
        {L"AVEncCommonRateControlMode", SetUi4(api.Get(), CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_CBR)},
        {L"AVEncCommonMeanBitRate", SetUi4(api.Get(), CODECAPI_AVEncCommonMeanBitRate, bps)},
        {L"AVEncCommonBufferSize", SetUi4(api.Get(), CODECAPI_AVEncCommonBufferSize, BufferBytes(bitrate_kbps))},
        {L"AVEncMPVGOPSize", SetUi4(api.Get(), CODECAPI_AVEncMPVGOPSize, gop)},
        {L"AVEncMPVDefaultBPictureCount", SetUi4(api.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, 0)},
        {L"AVEncH264CABACEnable", SetBool(api.Get(), CODECAPI_AVEncH264CABACEnable, true)},
    };
    if (record) {
        rejected.clear();
        for (auto& it : items) {
            if (FAILED(it.hr)) {
                if (!rejected.empty()) rejected += L",";
                rejected += it.name;
                Trace(L"  CODECAPI %s rejected (0x%08X)", it.name, static_cast<unsigned>(it.hr));
            }
        }
    }
}

HRESULT EncSession::SetTypes(const lcm_encoder_config& cfg) {
    HRESULT hr = S_OK;
    const UINT32 profiles[] = {eAVEncH264VProfile_Main, eAVEncH264VProfile_ConstrainedBase, eAVEncH264VProfile_Base};
    bool out_ok = false;
    for (UINT32 profile : profiles) {
        ComPtr<IMFMediaType> out;
        MFCreateMediaType(&out);
        out->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        out->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
        out->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(bitrate_kbps) * 1000u);
        MFSetAttributeSize(out.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(cfg.width), static_cast<UINT32>(cfg.height));
        MFSetAttributeRatio(out.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(cfg.fps_num), static_cast<UINT32>(cfg.fps_den));
        MFSetAttributeRatio(out.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        out->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        out->SetUINT32(MF_MT_MPEG2_PROFILE, profile);
        hr = mft->SetOutputType(0, out.Get(), 0);
        if (SUCCEEDED(hr)) {
            Trace(L"  output type ok, profile %u", profile);
            out_ok = true;
            break;
        }
        Trace(L"  SetOutputType profile %u failed (0x%08X)", profile, static_cast<unsigned>(hr));
    }
    if (!out_ok) return hr;

    const int32_t stride = (cfg.width + 63) & ~63;
    for (int attempt = 0; attempt < 2; ++attempt) {
        ComPtr<IMFMediaType> in;
        MFCreateMediaType(&in);
        in->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        in->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
        MFSetAttributeSize(in.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(cfg.width), static_cast<UINT32>(cfg.height));
        MFSetAttributeRatio(in.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(cfg.fps_num), static_cast<UINT32>(cfg.fps_den));
        MFSetAttributeRatio(in.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        in->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        if (attempt == 0) in->SetUINT32(MF_MT_DEFAULT_STRIDE, static_cast<UINT32>(stride));
        hr = mft->SetInputType(0, in.Get(), 0);
        if (SUCCEEDED(hr)) break;
        Trace(L"  SetInputType attempt %d failed (0x%08X)", attempt, static_cast<unsigned>(hr));
    }
    return hr;
}

// Creates the MFT and binds it to the shared D3D device.
//
// IMFActivate::ActivateObject on a hardware MFT makes MFPlat/combase open the driver's
// private COM catalog and register a registry watcher that is never released: every
// instance keeps 3 handles (event, key, wait packet) until the process exits, whatever
// is done on teardown (measured without LanCamera code). CoCreateInstance on the same
// CLSID does not, so `direct` is tried first and ActivateObject stays the fallback for
// encoders registered only in the driver catalog.
HRESULT EncSession::CreateTransform(const Candidate& c, bool direct) {
    HRESULT hr = S_OK;
    if (direct) {
        hr = CoCreateInstance(TransformClsid(c.activate.Get()), nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&mft));
    } else {
        hr = c.activate->ActivateObject(IID_PPV_ARGS(&mft));
        if (SUCCEEDED(hr)) activate = c.activate; // ShutdownObject on teardown
    }
    if (FAILED(hr)) return hr;
    ComPtr<IMFAttributes> attrs;
    if (SUCCEEDED(mft->GetAttributes(&attrs)) && attrs) {
        UINT32 is_async = 0;
        attrs->GetUINT32(MF_TRANSFORM_ASYNC, &is_async);
        async = is_async != 0;
        if (async) {
            hr = attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
            if (FAILED(hr)) return hr;
        }
        attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
        UINT32 d3d11_aware = 0;
        attrs->GetUINT32(MF_SA_D3D11_AWARE, &d3d11_aware);
        if (hw && d3d11_aware) {
            if (SUCCEEDED(GetSharedCodecD3D(d3d))) {
                const HRESULT mhr = mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(d3d.manager.Get()));
                Trace(L"  SET_D3D_MANAGER: 0x%08X", static_cast<unsigned>(mhr));
                if (FAILED(mhr)) {
                    d3d = CodecD3D{};
                    if (direct) return mhr; // let the regular activation decide
                }
            }
        }
    }
    return S_OK;
}

HRESULT EncSession::Activate(const Candidate& c) {
    name = ActivateName(c.activate.Get());
    hw = c.hw;
    enum_index = c.index;
    Trace(L"encoder: activating %s (%s)", name.c_str(), hw ? L"HW" : L"SW");
    const int64_t t_start = Now100ns();
    HRESULT hr = E_FAIL;
    if (hw && c.single_device) {
        hr = CreateTransform(c, true);
        Trace(L"  direct creation: 0x%08X", static_cast<unsigned>(hr));
        if (FAILED(hr)) {
            Teardown();
            async = false;
        }
    }
    if (FAILED(hr)) hr = CreateTransform(c, false);
    if (FAILED(hr)) return hr;
    mft.As(&api);
    activate_ms = (Now100ns() - t_start) / 1e4;
    return S_OK;
}

HRESULT EncSession::Open(const Candidate& c, const lcm_encoder_config& cfg) {
    const HRESULT hr = Activate(c);
    if (FAILED(hr)) return hr;
    return Configure(cfg);
}

HRESULT EncSession::Configure(const lcm_encoder_config& cfg) {
    bitrate_kbps = cfg.bitrate_kbps;
    width = cfg.width;
    height = cfg.height;
    fps_num = cfg.fps_num;
    fps_den = cfg.fps_den;
    const int64_t t_d3d = Now100ns();
    HRESULT hr = S_OK;
    ApplyCodecApi(cfg, false);
    hr = SetTypes(cfg);
    if (FAILED(hr)) return hr;
    ApplyCodecApi(cfg, true);

    MFT_OUTPUT_STREAM_INFO osi{};
    hr = mft->GetOutputStreamInfo(0, &osi);
    if (FAILED(hr)) return hr;
    provides_samples = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
    out_cb_size = std::max<DWORD>(osi.cbSize, static_cast<DWORD>(cfg.width) * cfg.height * 3 / 2);

    hr = mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    if (FAILED(hr)) return hr;
    hr = mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    if (FAILED(hr)) return hr;

    if (async) {
        ComPtr<IMFMediaEventGenerator> gen;
        hr = mft.As(&gen);
        if (FAILED(hr)) return hr;
        events = Make<EventCallback>(owner, id, gen.Get());
        hr = events->Arm();
        if (FAILED(hr)) return hr;
    }
    Trace(L"encoder open timing: activate+d3d %.1f ms, configure %.1f ms", activate_ms, (Now100ns() - t_d3d) / 1e4);
    Trace(L"encoder: using %s (%s, %s, provides_samples=%d, d3d=%s, rejected=[%s])", name.c_str(), hw ? L"HW" : L"SW",
        async ? L"async" : L"sync", provides_samples ? 1 : 0, d3d.device ? d3d.adapter_name.c_str() : L"none", rejected.c_str());
    return S_OK;
}

HRESULT EncSession::Restart(const lcm_encoder_config& cfg, int32_t kbps) {
    if (!mft) return E_UNEXPECTED;
    mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0); // frames inside the MFT (at most ~1) are dropped
    mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
    const int32_t old = bitrate_kbps;
    bitrate_kbps = kbps;
    HRESULT hr = SetTypes(cfg);
    if (SUCCEEDED(hr)) {
        ApplyCodecApi(cfg, true);
        hr = mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    }
    if (SUCCEEDED(hr)) hr = mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    if (FAILED(hr)) bitrate_kbps = old;
    inflight.clear();
    need_input = 0; // outstanding requests are cancelled by the flush; the MFT asks again
    restarted = true;
    return hr;
}

void EncSession::DisconnectEvents() {
    if (events) events->Disconnect();
}

void EncSession::Teardown() {
    DisconnectEvents();
    if (mft) {
        mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        ComPtr<IMFShutdown> sd;
        if (SUCCEEDED(mft.As(&sd))) sd->Shutdown();
    }
    events.Reset();
    api.Reset();
    mft.Reset();
    if (activate) activate->ShutdownObject();
    activate.Reset();
    d3d = CodecD3D{};
    inflight.clear();
    need_input = 0;
}

// ---------------------------------------------------------------------------
// lcm_encoder
// ---------------------------------------------------------------------------
void lcm_encoder::SetFatal(HRESULT hr, const wchar_t* what) {
    Trace(L"encoder fatal: %s (0x%08X)", what, static_cast<unsigned>(hr));
    HRESULT expected = S_OK;
    fatal.compare_exchange_strong(expected, FAILED(hr) ? hr : E_FAIL);
}

HRESULT lcm_encoder::Open() {
    frame_duration = static_cast<LONGLONG>(10'000'000LL * cfg.fps_den / cfg.fps_num);
    HRESULT hr = MF_E_TOPO_CODEC_NOT_FOUND;
    const int64_t t0 = Now100ns();
    std::vector<Candidate> candidates = EnumEncoders(cfg.flags);
    Trace(L"encoder enum: %zu candidates in %.1f ms", candidates.size(), (Now100ns() - t0) / 1e4);
    for (auto& c : candidates) {
        if (c.hw) {
            if (auto spare = SparePool::Get().Take(c.index)) {
                spare->owner = this;
                spare->id = next_session_id++;
                const int64_t tr = Now100ns();
                hr = spare->Configure(cfg);
                Trace(L"encoder: configured spare %s: 0x%08X in %.1f ms", spare->name.c_str(), static_cast<unsigned>(hr), (Now100ns() - tr) / 1e4);
                if (SUCCEEDED(hr)) {
                    session = std::move(spare);
                    info.is_hardware = 1;
                    wcsncpy_s(info.name, session->name.c_str(), _TRUNCATE);
                    FillSpare();
                    return S_OK;
                }
            }
        }
        auto s = std::make_unique<EncSession>();
        s->owner = this;
        s->id = next_session_id++;
        hr = s->Open(c, cfg);
        if (SUCCEEDED(hr)) {
            session = std::move(s);
            info.is_hardware = session->hw ? 1 : 0;
            wcsncpy_s(info.name, session->name.c_str(), _TRUNCATE);
            FillSpare();
            return S_OK;
        }
        Trace(L"encoder: candidate failed (0x%08X)", static_cast<unsigned>(hr));
    }
    return hr;
}

void lcm_encoder::SpawnHelper(std::function<void()> fn) {
    std::lock_guard<std::mutex> lock(helper_mutex);
    helpers.emplace_back([fn = std::move(fn)] {
        ComThread com;
        fn();
    });
}

namespace {
struct SpareArg {
    int index;
    HMODULE module;
};
DWORD WINAPI SpareThread(void* p) {
    std::unique_ptr<SpareArg> arg(static_cast<SpareArg*>(p));
    const int index = arg->index;
    const HMODULE module = arg->module;
    // Stay out of the way of the stream that is starting: wait, then activate at
    // below-normal priority.
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
    Sleep(kSpareDelayMs);
    {
        ComThread com;
        std::unique_ptr<EncSession> spare;
        for (auto& cand : EnumEncoders(LCM_ENC_FLAG_REQUIRE_HW)) {
            if (cand.index != index) continue;
            spare = std::make_unique<EncSession>();
            if (FAILED(spare->Activate(cand))) spare.reset();
            break;
        }
        Trace(L"encoder: spare MFT %s", spare ? L"ready" : L"failed");
        SparePool::Get().EndFill(index, std::move(spare));
    }
    arg.reset();
    FreeLibraryAndExitThread(module, 0);
}
} // namespace

void lcm_encoder::FillSpare() {
    if (!session || !session->hw) return;
    const int index = session->enum_index;
    if (!SparePool::Get().BeginFill(index)) return;
    // Runs on a detached thread so lcm_encoder_close never waits for it. The thread
    // holds a reference on this DLL (released by FreeLibraryAndExitThread) so the
    // module cannot be unloaded underneath it.
    HMODULE self = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(&SpareThread), &self)) {
        SparePool::Get().EndFill(index, nullptr);
        return;
    }
    auto* arg = new SpareArg{index, self};
    HANDLE t = CreateThread(nullptr, 0, &SpareThread, arg, 0, nullptr);
    if (!t) {
        delete arg;
        FreeLibrary(self);
        SparePool::Get().EndFill(index, nullptr);
        return;
    }
    CloseHandle(t);
}

void lcm_encoder::JoinHelpers() {
    for (;;) {
        std::vector<std::thread> list;
        {
            std::lock_guard<std::mutex> lock(helper_mutex);
            list.swap(helpers);
        }
        if (list.empty()) return;
        for (auto& t : list) t.join();
    }
}

void lcm_encoder::Retire(std::unique_ptr<EncSession> old) {
    if (!old) return;
    old->DisconnectEvents(); // no more events reference it from now on
    EncSession* raw = old.release();
    SpawnHelper([raw] { delete raw; }); // flush/shutdown off the worker (~30 ms on QSV)
}

void lcm_encoder::StartRebuild() {
    if (rebuilding || !session) return;
    rebuilding = true;
    lcm_encoder_config c = cfg;
    const bool hw = session->hw;
    const int index = session->enum_index;
    lcm_encoder* self = this;
    const uint64_t id = next_session_id++;
    SpawnHelper([self, c, hw, index, id] {
        // A fresh IMFActivate is needed: activating the current one again would
        // return the running MFT.
        HRESULT hr = E_FAIL;
        std::unique_ptr<EncSession> fresh = hw ? SparePool::Get().Take(index) : nullptr;
        if (fresh) {
            fresh->owner = self;
            fresh->id = id;
            hr = fresh->Configure(c);
        } else {
            std::vector<Candidate> list = EnumEncoders(hw ? LCM_ENC_FLAG_REQUIRE_HW : LCM_ENC_FLAG_FORCE_SW);
            fresh = std::make_unique<EncSession>();
            fresh->owner = self;
            fresh->id = id;
            for (auto& cand : list) {
                if (cand.hw == hw && cand.index == index) {
                    hr = fresh->Open(cand, c);
                    break;
                }
            }
        }
        if (FAILED(hr)) {
            Trace(L"encoder rebuild failed (0x%08X)", static_cast<unsigned>(hr));
            fresh.reset();
        }
        // The box deletes the session if the worker discards the task (encoder closing).
        auto box = std::make_shared<std::unique_ptr<EncSession>>(std::move(fresh));
        self->worker.Post([self, box] { self->OnRebuilt(box->release()); });
    });
}

void lcm_encoder::OnRebuilt(EncSession* fresh_raw) {
    std::unique_ptr<EncSession> fresh(fresh_raw);
    rebuilding = false;
    if (!fresh) {
        // Keep encoding at the old rate rather than failing the stream.
        return;
    }
    Trace(L"encoder: switching to rebuilt session (%d kbps)", fresh->bitrate_kbps);
    // Frames still inside the old MFT are dropped; the new session starts with an IDR.
    Retire(std::move(session));
    session = std::move(fresh);
    force_next_key = true;
    if (session->bitrate_kbps != cfg.bitrate_kbps) StartRebuild(); // changed again meanwhile
    Pump();
}

HRESULT lcm_encoder::RestartForBitrate(int32_t kbps) {
    EncSession* s = session.get();
    const int64_t t0 = Now100ns();
    const int32_t old = s->bitrate_kbps;
    const HRESULT rhr = s->Restart(cfg, kbps);
    Trace(L"bitrate %d kbps via streaming restart: 0x%08X in %.2f ms", kbps, static_cast<unsigned>(rhr), (Now100ns() - t0) / 1e4);
    force_next_key = true;
    if (FAILED(rhr)) {
        // Restore the old rate so the stream continues, then build a new MFT.
        if (FAILED(s->Restart(cfg, old))) SetFatal(rhr, L"encoder restart");
        else StartRebuild();
    }
    Pump();
    return rhr;
}

void lcm_encoder::OnEvent(uint64_t session_id, MediaEventType type, IMFMediaEvent* ev) {
    if (!session || session_id != session->id || !session->async) return; // stale event of a retired session
    switch (type) {
    case METransformNeedInput:
        ++session->need_input;
        Pump();
        break;
    case METransformHaveOutput: {
        const HRESULT hr = ProcessOutputOnce();
        if (SUCCEEDED(hr)) session->restarted = false;
        else if (hr != MF_E_TRANSFORM_NEED_MORE_INPUT) {
            if (session->restarted) Trace(L"ignoring ProcessOutput 0x%08X after restart", static_cast<unsigned>(hr));
            else SetFatal(hr, L"ProcessOutput (async)");
        }
        break;
    }
    case METransformDrainComplete:
        if (session->restart_kbps > 0) {
            const int32_t kbps = session->restart_kbps;
            session->restart_kbps = 0;
            RestartForBitrate(kbps);
        }
        break;
    case MEError: {
        HRESULT status = E_FAIL;
        if (ev) ev->GetStatus(&status);
        SetFatal(status, L"MEError from encoder MFT");
        break;
    }
    default: break;
    }
}

void lcm_encoder::Pump() {
    if (!session || !session->mft || FAILED(fatal.load())) return;
    if (session->restart_kbps > 0) {
        if (Now100ns() < session->restart_deadline) return; // hold input while draining
        Trace(L"encoder: drain timeout, restarting anyway");
        const int32_t kbps = session->restart_kbps;
        session->restart_kbps = 0;
        RestartForBitrate(kbps);
        return; // RestartForBitrate pumps
    }
    for (;;) {
        if (session->async && session->need_input <= 0) return;
        PendingFrame p;
        {
            std::lock_guard<std::mutex> lock(pending_mutex);
            if (pending.empty()) return;
            p = std::move(pending.front());
            pending.pop_front();
        }
        const HRESULT hr = Feed(p);
        if (FAILED(hr)) {
            SetFatal(hr, L"ProcessInput");
            return;
        }
        if (session->async) --session->need_input;
        else DrainSync();
    }
}

HRESULT lcm_encoder::Feed(PendingFrame& p) {
    EncSession& s = *session;
    if ((p.force_key || force_next_key) && s.api) {
        const HRESULT khr = SetUi4(s.api.Get(), CODECAPI_AVEncVideoForceKeyFrame, 1);
        if (FAILED(khr)) Trace(L"ForceKeyFrame rejected (0x%08X)", static_cast<unsigned>(khr));
    }
    force_next_key = false;
    ComPtr<IMFSample> sample;
    const LONGLONG t = next_time;
    HRESULT hr = CreateSampleFromFrame(p.frame.Get(), t, frame_duration, &sample);
    if (FAILED(hr)) return hr;
    next_time += frame_duration;
    s.inflight.push_back({t, p.frame->capture_100ns, p.frame->sequence});
    hr = s.mft->ProcessInput(0, sample.Get(), 0);
    if (hr == MF_E_NOTACCEPTING && !s.async) {
        DrainSync();
        hr = s.mft->ProcessInput(0, sample.Get(), 0);
    }
    if (FAILED(hr)) {
        s.inflight.pop_back();
        if (hr == MF_E_NOTACCEPTING) { dropped.fetch_add(1); return S_OK; }
    }
    return hr;
}

void lcm_encoder::DrainSync() {
    for (int guard = 0; guard < 16; ++guard) {
        const HRESULT hr = ProcessOutputOnce();
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return;
        if (FAILED(hr)) {
            SetFatal(hr, L"ProcessOutput (sync)");
            return;
        }
    }
}

HRESULT lcm_encoder::ProcessOutputOnce() {
    EncSession& s = *session;
    MFT_OUTPUT_DATA_BUFFER ob{};
    ComPtr<IMFSample> own;
    if (!s.provides_samples) {
        ComPtr<IMFMediaBuffer> buf;
        HRESULT hr = MFCreateMemoryBuffer(s.out_cb_size, &buf);
        if (FAILED(hr)) return hr;
        MFCreateSample(&own);
        own->AddBuffer(buf.Get());
        ob.pSample = own.Get();
    }
    DWORD status = 0;
    HRESULT hr = s.mft->ProcessOutput(0, 1, &ob, &status);
    if (ob.pEvents) ob.pEvents->Release();
    ComPtr<IMFSample> got;
    if (s.provides_samples) got.Attach(ob.pSample);
    else got = own;
    if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
        ComPtr<IMFMediaType> t;
        hr = s.mft->GetOutputAvailableType(0, 0, &t);
        if (SUCCEEDED(hr)) hr = s.mft->SetOutputType(0, t.Get(), 0);
        MFT_OUTPUT_STREAM_INFO osi{};
        if (SUCCEEDED(s.mft->GetOutputStreamInfo(0, &osi))) {
            s.provides_samples = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
            s.out_cb_size = std::max(s.out_cb_size, osi.cbSize);
        }
        Trace(L"encoder output stream change -> 0x%08X", static_cast<unsigned>(hr));
        return FAILED(hr) ? hr : S_OK;
    }
    if (FAILED(hr)) return hr;
    if (got) Deliver(got.Get());
    return S_OK;
}

void lcm_encoder::Deliver(IMFSample* sample) {
    EncSession& s = *session;
    if (FAILED(CopySampleBytes(sample, out_bytes)) || out_bytes.empty()) return;
    LONGLONG t = 0;
    InflightMeta meta{};
    bool have_meta = false;
    if (SUCCEEDED(sample->GetSampleTime(&t))) {
        while (!s.inflight.empty() && s.inflight.front().time < t - frame_duration / 2) s.inflight.pop_front(); // outputs skipped by the MFT
    }
    if (!s.inflight.empty()) {
        meta = s.inflight.front();
        s.inflight.pop_front();
        have_meta = true;
    }
    if (!have_meta) return; // nothing to attribute (should not happen)

    if (!SplitAnnexB(out_bytes.data(), out_bytes.size(), nals)) {
        Trace(L"encoder produced non Annex-B output (%zu bytes)", out_bytes.size());
        return;
    }
    const bool key = HasNal(nals, kNalIdr);
    const bool has_sps = HasNal(nals, kNalSps);
    const bool has_pps = HasNal(nals, kNalPps);
    if (has_sps && has_pps) {
        param_sets.clear();
        for (auto& n : nals)
            if (n.type == kNalSps || n.type == kNalPps) AppendAnnexB(param_sets, n);
    }
    const uint8_t* data = out_bytes.data();
    size_t size = out_bytes.size();
    if (key && !(has_sps && has_pps)) {
        // Prefer the sequence header of the current output type (valid for this session).
        ComPtr<IMFMediaType> t2;
        UINT32 len = 0;
        if (SUCCEEDED(s.mft->GetOutputCurrentType(0, &t2)) && SUCCEEDED(t2->GetBlobSize(MF_MT_MPEG_SEQUENCE_HEADER, &len)) && len > 0) {
            std::vector<uint8_t> hdr(len);
            std::vector<NalUnit> hn;
            if (SUCCEEDED(t2->GetBlob(MF_MT_MPEG_SEQUENCE_HEADER, hdr.data(), len, nullptr)) && SplitAnnexB(hdr.data(), hdr.size(), hn)) {
                param_sets.clear();
                for (auto& n : hn)
                    if (n.type == kNalSps || n.type == kNalPps) AppendAnnexB(param_sets, n);
            }
        }
        packet.clear();
        size_t i = 0;
        if (!nals.empty() && nals[0].type == kNalAud) { AppendAnnexB(packet, nals[0]); i = 1; } // AUD stays first
        packet.insert(packet.end(), param_sets.begin(), param_sets.end());
        for (; i < nals.size(); ++i) AppendAnnexB(packet, nals[i]);
        data = packet.data();
        size = packet.size();
    }
    if (on_packet)
        on_packet(user, data, static_cast<int32_t>(size), meta.capture_100ns, meta.sequence, key ? LCM_PACKET_FLAG_KEYFRAME : 0u);
}

// ---------------------------------------------------------------------------
// C API
// ---------------------------------------------------------------------------
namespace {
HandleRegistry& EncHandles() {
    static HandleRegistry* r = new HandleRegistry(); // process lifetime
    return *r;
}
} // namespace

LCM_API lcm_result LCM_CALL lcm_encoder_create(const lcm_encoder_config* config, lcm_packet_callback on_packet, void* user, lcm_encoder** out_encoder) {
    if (!config || !out_encoder) return E_POINTER;
    *out_encoder = nullptr;
    const lcm_encoder_config& c = *config;
    if (c.width < 16 || c.height < 16 || c.width > 8192 || c.height > 8192 || (c.width & 1) || (c.height & 1))
        return Fail(E_INVALIDARG, L"encoder: invalid size");
    if (c.fps_num <= 0 || c.fps_den <= 0 || c.bitrate_kbps <= 0 || c.bitrate_kbps > 500000 || c.gop_frames < 0)
        return Fail(E_INVALIDARG, L"encoder: invalid rate/bitrate/gop");
    if ((c.flags & LCM_ENC_FLAG_FORCE_SW) && (c.flags & LCM_ENC_FLAG_REQUIRE_HW))
        return Fail(E_INVALIDARG, L"encoder: FORCE_SW and REQUIRE_HW are exclusive");
    auto* enc = new (std::nothrow) lcm_encoder();
    if (!enc) return E_OUTOFMEMORY;
    enc->cfg = c;
    if (enc->cfg.gop_frames == 0) enc->cfg.gop_frames = std::max(1, 2 * c.fps_num / c.fps_den);
    enc->on_packet = on_packet;
    enc->user = user;
    enc->worker.Start(L"lcm-encoder");
    const HRESULT hr = enc->worker.Invoke([enc] { return enc->Open(); });
    if (FAILED(hr)) {
        enc->worker.Stop([enc] { enc->session.reset(); });
        delete enc;
        return Fail(hr, L"encoder: no usable H.264 encoder MFT");
    }
    EncHandles().Add(enc);
    *out_encoder = enc;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_encoder_encode(lcm_encoder* encoder, const lcm_frame* frame, int32_t force_keyframe) {
    if (!encoder || !frame) return E_POINTER;
    HandleRegistry::Scope call(EncHandles(), encoder);
    if (!call) return MF_E_SHUTDOWN;
    const Frame* f = AsFrame(frame);
    // Signal-loop prevention (defence in depth): never encode decoded / composited frames.
    if ((f->flags & LCM_FRAME_STICKY_MASK) && !(encoder->cfg.flags & LCM_ENC_FLAG_ALLOW_DERIVED))
        return Fail(E_ACCESSDENIED, L"encoder: refusing decoded/composited frame (signal loop prevention)");
    if (f->width != encoder->cfg.width || f->height != encoder->cfg.height)
        return Fail(E_INVALIDARG, L"encoder: frame size does not match configuration");
    const HRESULT fatal = encoder->fatal.load();
    if (FAILED(fatal)) return Fail(fatal, L"encoder: MFT failed earlier");
    {
        std::lock_guard<std::mutex> lock(encoder->pending_mutex);
        lcm_frame_addref(const_cast<lcm_frame*>(frame));
        encoder->pending.push_back({FrameRef(const_cast<Frame*>(f)), force_keyframe != 0});
        // At 15 fps, two queued inputs already represent 133 ms. Keep the
        // newest unencoded input and carry the IDR request forward on drops.
        const size_t limit = encoder->cfg.fps_num <= 15LL * encoder->cfg.fps_den ? 1 : kMaxPending;
        while (encoder->pending.size() > limit) {
            const bool force = encoder->pending.front().force_key;
            encoder->pending.pop_front();
            encoder->pending.front().force_key |= force;
            encoder->dropped.fetch_add(1);
        }
    }
    lcm_encoder* enc = encoder;
    if (!encoder->worker.Post([enc] { enc->Pump(); })) return MF_E_SHUTDOWN;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_encoder_set_bitrate(lcm_encoder* encoder, int32_t bitrate_kbps) {
    if (!encoder) return E_POINTER;
    HandleRegistry::Scope call(EncHandles(), encoder);
    if (!call) return MF_E_SHUTDOWN;
    if (bitrate_kbps <= 0 || bitrate_kbps > 500000) return E_INVALIDARG;
    lcm_encoder* enc = encoder;
    return encoder->worker.Invoke([enc, bitrate_kbps]() -> HRESULT {
        enc->cfg.bitrate_kbps = bitrate_kbps;
        EncSession* s = enc->session.get();
        if (!s) return E_UNEXPECTED;
        if (s->restart_kbps > 0) { s->restart_kbps = bitrate_kbps; return S_FALSE; } // draining for a restart
        if (s->bitrate_kbps == bitrate_kbps) return S_OK;
        if (s->api) {
            const ULONG bps = static_cast<ULONG>(bitrate_kbps) * 1000u;
            const HRESULT hr = SetUi4(s->api.Get(), CODECAPI_AVEncCommonMeanBitRate, bps);
            // Intel QSV answers S_FALSE (IsModifiable = S_FALSE) and keeps the old rate: verify.
            VARIANT v;
            VariantInit(&v);
            const bool applied = hr == S_OK && SUCCEEDED(s->api->GetValue(&CODECAPI_AVEncCommonMeanBitRate, &v)) && v.vt == VT_UI4 && v.ulVal == bps;
            VariantClear(&v);
            if (applied) {
                SetUi4(s->api.Get(), CODECAPI_AVEncCommonBufferSize, BufferBytes(bitrate_kbps));
                s->bitrate_kbps = bitrate_kbps;
                Trace(L"bitrate %d kbps applied live", bitrate_kbps);
                return S_OK;
            }
            Trace(L"live bitrate change not supported (0x%08X)", static_cast<unsigned>(hr));
            // Intel QSV takes a new rate only from the output type while not streaming:
            // drain (frames already submitted are still delivered), end streaming,
            // re-set the types and restart (~5 ms, the MFT instance is kept).
            if (s->async) {
                const HRESULT dhr = s->mft->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0);
                if (SUCCEEDED(dhr)) {
                    s->restart_kbps = bitrate_kbps;
                    s->restart_deadline = Now100ns() + 500 * 10000; // DrainComplete normally arrives within ~10 ms
                    return S_FALSE;
                }
            } else {
                enc->DrainSync();
            }
            enc->RestartForBitrate(bitrate_kbps);
            return S_FALSE;
        }
        enc->StartRebuild();
        return S_FALSE; // applied when the rebuilt session takes over (starts with an IDR)
    });
}

LCM_API lcm_result LCM_CALL lcm_encoder_get_info(lcm_encoder* encoder, lcm_codec_info* out_info) {
    if (!encoder || !out_info) return E_POINTER;
    HandleRegistry::Scope call(EncHandles(), encoder);
    if (!call) return MF_E_SHUTDOWN;
    lcm_encoder* enc = encoder;
    lcm_codec_info tmp{};
    const HRESULT hr = encoder->worker.Invoke([enc, &tmp]() -> HRESULT { tmp = enc->info; return S_OK; });
    if (FAILED(hr)) return hr;
    *out_info = tmp;
    return S_OK;
}

LCM_API void LCM_CALL lcm_encoder_close(lcm_encoder* encoder) {
    if (!encoder) return;
    lcm_encoder* enc = encoder;
    if (!EncHandles().Close(enc)) return; // waits for calls in flight (e.g. set_bitrate on another thread)
    enc->worker.Stop([enc] {
        enc->session.reset();
    });
    enc->JoinHelpers(); // a builder that finishes now finds the worker stopped and deletes its session
    {
        std::lock_guard<std::mutex> lock(enc->pending_mutex);
        enc->pending.clear();
    }
    delete enc;
}
