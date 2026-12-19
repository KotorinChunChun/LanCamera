// H.264 decoder (Media Foundation MFT; DXVA via D3D11 or software). Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Threading: lcm_decoder_decode() parses the access unit on the caller's thread
// (keyframe gating and frame_num gap detection), copies it and queues it to the
// decoder's worker thread (MTA), which owns the MFT and invokes the frame callback.
// Low latency: CODECAPI_AVLowLatencyMode is set, so each access unit produces its
// picture immediately (no reorder delay).
// Loss handling: the decoder starts in "needs keyframe" state, drops every access
// unit until an IDR arrives, and re-enters that state when a gap in frame_num
// (a lost reference picture), unparsable input or an MFT error is detected.
#include "codec_d3d.h"
#include "codec_util.h"
#include <codecapi.h>
#include <mferror.h>
#include <strmif.h>
#include <algorithm>
#include <cstring>

using namespace lcm;
using namespace lcm::codec;

namespace {

constexpr int kMaxQueued = 16;
constexpr int64_t kOutputPoll100ns = 40 * 10000; // max wait for a late picture // access units waiting for the worker before input is refused

struct DecMeta {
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
    if (FAILED(hr)) hr = SetUi4(api, g, v ? 1 : 0);
    return hr;
}

void CopyPlane(uint8_t* dst, int32_t dst_pitch, const uint8_t* src, int32_t src_pitch, int32_t width_bytes, int32_t rows) {
    for (int32_t r = 0; r < rows; ++r) std::memcpy(dst + static_cast<size_t>(r) * dst_pitch, src + static_cast<size_t>(r) * src_pitch, static_cast<size_t>(width_bytes));
}

} // namespace

struct lcm_decoder {
    uint32_t flags = 0;
    uint64_t origin_id = 0;
    lcm_frame_callback on_frame = nullptr;
    void* user = nullptr;
    Worker worker;
    lcm_codec_info info{};
    std::atomic<int32_t> needs_key{1};
    std::atomic<int32_t> queued{0};

    // Caller thread only
    FrameNumTracker tracker;
    std::vector<NalUnit> nals;

    // Worker thread only
    ComPtr<IMFActivate> activate;
    ComPtr<IMFTransform> mft;
    CodecD3D d3d;
    bool hw = false;
    bool provides_samples = false;
    DWORD out_cb_size = 0;
    ComPtr<IMFMediaBuffer> out_buffer; // SW mode output buffer, valid for the current output type only
    bool type_ready = false;
    UINT32 frame_w = 0, frame_h = 0; // decoded surface size (may include padding rows)
    int32_t crop_x = 0, crop_y = 0, crop_w = 0, crop_h = 0;
    LONG type_stride = 0;
    ComPtr<ID3D11Texture2D> staging;
    D3D11_TEXTURE2D_DESC staging_desc{};
    LONGLONG next_time = 0;
    std::deque<DecMeta> inflight;
    bool discard_until_idr = false;

    HRESULT Open();
    HRESULT TryOpen(IMFActivate* act, bool want_hw);
    void Teardown();
    HRESULT NegotiateOutput();
    void DecodeOne(std::vector<uint8_t>& au, int64_t capture, int64_t sequence, bool idr, bool has_slice);
    HRESULT Drain(int* emitted = nullptr);
    int64_t no_output_count = 0;
    void OnError(HRESULT hr, const wchar_t* what);
    HRESULT Emit(IMFSample* sample);
};

HRESULT lcm_decoder::TryOpen(IMFActivate* act, bool want_hw) {
    const std::wstring name = ActivateName(act);
    Trace(L"decoder: trying %s (%s)", name.c_str(), want_hw ? L"HW/DXVA" : L"SW");
    HRESULT hr = act->ActivateObject(IID_PPV_ARGS(&mft));
    if (FAILED(hr)) return hr;
    activate = act;
    ComPtr<IMFAttributes> attrs;
    UINT32 d3d11_aware = 0;
    if (SUCCEEDED(mft->GetAttributes(&attrs)) && attrs) {
        UINT32 is_async = 0;
        attrs->GetUINT32(MF_TRANSFORM_ASYNC, &is_async);
        if (is_async) return MF_E_UNSUPPORTED_SERVICE; // only synchronous decoders are driven here
        const HRESULT llhr = attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
        UINT32 ll = 0;
        attrs->GetUINT32(MF_LOW_LATENCY, &ll);
        Trace(L"  MF_LOW_LATENCY set 0x%08X, read back %u", static_cast<unsigned>(llhr), ll);
        attrs->GetUINT32(MF_SA_D3D11_AWARE, &d3d11_aware);
    }
    ComPtr<ICodecAPI> api;
    if (SUCCEEDED(mft.As(&api))) {
        HRESULT lhr = SetBool(api.Get(), CODECAPI_AVLowLatencyMode, true);
        if (FAILED(lhr)) Trace(L"  CODECAPI AVLowLatencyMode rejected (0x%08X)", static_cast<unsigned>(lhr));
        VARIANT v;
        VariantInit(&v);
        const HRESULT ghr = api->GetValue(&CODECAPI_AVLowLatencyMode, &v);
        Trace(L"  AVLowLatencyMode set 0x%08X, read back 0x%08X vt=%d value=%d", static_cast<unsigned>(lhr), static_cast<unsigned>(ghr), v.vt,
            v.vt == VT_BOOL ? (v.boolVal ? 1 : 0) : static_cast<int>(v.ulVal));
        VariantClear(&v);
        lhr = SetUi4(api.Get(), CODECAPI_AVDecVideoAcceleration_H264, want_hw ? 1 : 0);
        if (FAILED(lhr)) Trace(L"  CODECAPI AVDecVideoAcceleration_H264 rejected (0x%08X)", static_cast<unsigned>(lhr));
    }
    if (want_hw) {
        if (!d3d11_aware) return MF_E_UNSUPPORTED_D3D_TYPE;
        hr = GetSharedCodecD3D(d3d);
        if (FAILED(hr)) return hr;
        hr = mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(d3d.manager.Get()));
        if (FAILED(hr)) return hr;
    }
    ComPtr<IMFMediaType> in;
    MFCreateMediaType(&in);
    in->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    in->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
    in->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    hr = mft->SetInputType(0, in.Get(), 0);
    if (FAILED(hr)) return hr;
    hr = NegotiateOutput();
    if (FAILED(hr)) return hr;
    hr = mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    if (FAILED(hr)) return hr;
    hr = mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    if (FAILED(hr)) return hr;
    hw = want_hw;
    info.is_hardware = want_hw ? 1 : 0;
    wcsncpy_s(info.name, name.c_str(), _TRUNCATE);
    Trace(L"decoder: using %s (%s, d3d=%s)", name.c_str(), want_hw ? L"DXVA" : L"SW", d3d.device ? d3d.adapter_name.c_str() : L"none");
    return S_OK;
}

HRESULT lcm_decoder::NegotiateOutput() {
    // A new output type invalidates every buffer sized for the old one.
    out_buffer.Reset();
    staging.Reset();
    type_ready = false;
    HRESULT hr = S_OK;
    for (DWORD i = 0;; ++i) {
        ComPtr<IMFMediaType> t;
        hr = mft->GetOutputAvailableType(0, i, &t);
        if (FAILED(hr)) return hr;
        GUID sub{};
        t->GetGUID(MF_MT_SUBTYPE, &sub);
        if (sub != MFVideoFormat_NV12) continue;
        hr = mft->SetOutputType(0, t.Get(), 0);
        if (FAILED(hr)) return hr;
        MFGetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, &frame_w, &frame_h);
        MFVideoArea area{};
        if (SUCCEEDED(t->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area), nullptr)) ||
            SUCCEEDED(t->GetBlob(MF_MT_GEOMETRIC_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area), nullptr))) {
            crop_x = area.OffsetX.value;
            crop_y = area.OffsetY.value;
            crop_w = area.Area.cx;
            crop_h = area.Area.cy;
        } else {
            crop_x = crop_y = 0;
            crop_w = static_cast<int32_t>(frame_w);
            crop_h = static_cast<int32_t>(frame_h);
        }
        crop_w &= ~1;
        crop_h &= ~1;
        crop_x &= ~1;
        crop_y &= ~1;
        UINT32 stride = 0;
        if (SUCCEEDED(t->GetUINT32(MF_MT_DEFAULT_STRIDE, &stride))) type_stride = static_cast<LONG>(stride);
        else {
            LONG s = 0;
            MFGetStrideForBitmapInfoHeader(MFVideoFormat_NV12.Data1, frame_w, &s);
            type_stride = s;
        }
        if (type_stride < 0) type_stride = -type_stride;
        MFT_OUTPUT_STREAM_INFO osi{};
        hr = mft->GetOutputStreamInfo(0, &osi);
        if (FAILED(hr)) return hr;
        provides_samples = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
        out_cb_size = osi.cbSize;
        type_ready = crop_w >= 2 && crop_h >= 2 && frame_w >= static_cast<UINT32>(crop_x + crop_w) && frame_h >= static_cast<UINT32>(crop_y + crop_h);
        Trace(L"decoder output NV12 %ux%u crop %d,%d %dx%d stride %ld provides=%d cb=%lu", frame_w, frame_h, crop_x, crop_y, crop_w, crop_h,
            type_stride, provides_samples ? 1 : 0, out_cb_size);
        return S_OK;
    }
}

void lcm_decoder::Teardown() {
    if (mft) {
        mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
    }
    out_buffer.Reset();
    staging.Reset();
    mft.Reset();
    if (activate) activate->ShutdownObject();
    activate.Reset();
    d3d = CodecD3D{};
    inflight.clear();
}

HRESULT lcm_decoder::Open() {
    std::vector<ComPtr<IMFActivate>> list;
    HRESULT hr = EnumMfts(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER,
        MFVideoFormat_H264, MFVideoFormat_NV12, list);
    if (FAILED(hr)) return hr;
    if (list.empty()) return MF_E_TOPO_CODEC_NOT_FOUND;
    const bool try_hw = !(flags & LCM_DEC_FLAG_FORCE_SW);
    hr = MF_E_TOPO_CODEC_NOT_FOUND;
    if (try_hw) {
        for (auto& a : list) {
            hr = TryOpen(a.Get(), true);
            if (SUCCEEDED(hr)) return S_OK;
            Trace(L"decoder: HW candidate failed (0x%08X)", static_cast<unsigned>(hr));
            Teardown();
        }
    }
    for (auto& a : list) {
        hr = TryOpen(a.Get(), false);
        if (SUCCEEDED(hr)) return S_OK;
        Trace(L"decoder: SW candidate failed (0x%08X)", static_cast<unsigned>(hr));
        Teardown();
    }
    return hr;
}

void lcm_decoder::OnError(HRESULT hr, const wchar_t* what) {
    Trace(L"decoder error: %s (0x%08X) -> waiting for IDR", what, static_cast<unsigned>(hr));
    needs_key.store(1);
    discard_until_idr = true;
    if (mft) mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
    inflight.clear();
}

void lcm_decoder::DecodeOne(std::vector<uint8_t>& au, int64_t capture, int64_t sequence, bool idr, bool has_slice) {
    queued.fetch_sub(1);
    if (!mft) return;
    if (discard_until_idr) {
        if (!idr) return;
        discard_until_idr = false;
    }
    ComPtr<IMFMediaBuffer> buf;
    HRESULT hr = MFCreateMemoryBuffer(static_cast<DWORD>(au.size()), &buf);
    if (FAILED(hr)) { OnError(hr, L"MFCreateMemoryBuffer"); return; }
    BYTE* p = nullptr;
    buf->Lock(&p, nullptr, nullptr);
    std::memcpy(p, au.data(), au.size());
    buf->Unlock();
    buf->SetCurrentLength(static_cast<DWORD>(au.size()));
    ComPtr<IMFSample> sample;
    MFCreateSample(&sample);
    sample->AddBuffer(buf.Get());
    const LONGLONG t = next_time;
    next_time += 333333;
    sample->SetSampleTime(t);
    sample->SetSampleDuration(333333);
    if (idr) sample->SetUINT32(MFSampleExtension_CleanPoint, TRUE);
    inflight.push_back({t, capture, sequence});
    while (inflight.size() > 64) inflight.pop_front();
    hr = mft->ProcessInput(0, sample.Get(), 0);
    if (hr == MF_E_NOTACCEPTING) {
        const HRESULT dhr = Drain();
        if (FAILED(dhr)) { OnError(dhr, L"ProcessOutput"); return; }
        hr = mft->ProcessInput(0, sample.Get(), 0);
    }
    if (FAILED(hr)) { OnError(hr, L"ProcessInput"); return; }
    int emitted = 0;
    hr = Drain(&emitted);
    if (FAILED(hr)) { OnError(hr, L"ProcessOutput"); return; }
    if (emitted == 0 && has_slice) {
        // The MS decoder sometimes finishes a picture on an internal thread after
        // ProcessInput returned (seen on the first IDR in software mode). Poll briefly
        // so that every access unit still yields its picture without waiting for
        // the next input (1 in -> 1 out).
        ++no_output_count;
        const int64_t deadline = Now100ns() + kOutputPoll100ns;
        int spins = 0;
        while (emitted == 0 && Now100ns() < deadline) {
            if (++spins < 50) SwitchToThread();
            else Sleep(1);
            hr = Drain(&emitted);
            if (FAILED(hr)) { OnError(hr, L"ProcessOutput"); return; }
        }
        Trace(L"decoder: late output for seq %lld (idr=%d): %s after %d polls", sequence, idr ? 1 : 0, emitted ? L"got it" : L"none", spins);
    }
}

HRESULT lcm_decoder::Drain(int* emitted) {
    if (emitted) *emitted = 0;
    for (int guard = 0; guard < 32; ++guard) {
        MFT_OUTPUT_DATA_BUFFER ob{};
        ComPtr<IMFSample> hold;
        if (!provides_samples) {
            // The buffer is reused while the output type is unchanged; the sample
            // is created per call (the MS decoder fails with E_FAIL when the same
            // IMFSample is passed again).
            if (!out_buffer) {
                const DWORD need = std::max<DWORD>(out_cb_size, static_cast<DWORD>(type_stride) * frame_h * 3 / 2);
                HRESULT ahr = MFCreateAlignedMemoryBuffer(need, MF_64_BYTE_ALIGNMENT, &out_buffer);
                if (FAILED(ahr)) return ahr;
            }
            HRESULT shr = MFCreateSample(&hold);
            if (SUCCEEDED(shr)) shr = hold->AddBuffer(out_buffer.Get());
            if (FAILED(shr)) return shr;
            out_buffer->SetCurrentLength(0);
            ob.pSample = hold.Get();
        }
        DWORD status = 0;
        HRESULT hr = mft->ProcessOutput(0, 1, &ob, &status);
        if (ob.pEvents) ob.pEvents->Release();
        ComPtr<IMFSample> got;
        if (provides_samples) got.Attach(ob.pSample);
        else got = ob.pSample;
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return S_OK;
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
            hr = NegotiateOutput();
            if (FAILED(hr)) return hr;
            continue;
        }
        if (FAILED(hr)) {
            Trace(L"decoder: ProcessOutput 0x%08X at iteration %d (status 0x%X, dwStatus 0x%X)", static_cast<unsigned>(hr), guard, status, ob.dwStatus);
            return hr;
        }
        if (got) {
            hr = Emit(got.Get());
            if (emitted && SUCCEEDED(hr)) ++*emitted;
            if (FAILED(hr)) {
                // The picture is lost: report it like a decode error (needs_keyframe -> PLI)
                // instead of silently freezing the output.
                Trace(L"decoder: output conversion failed (0x%08X)", static_cast<unsigned>(hr));
                return hr;
            }
        }
    }
    return S_OK;
}

HRESULT lcm_decoder::Emit(IMFSample* sample) {
    if (!type_ready) return MF_E_TRANSFORM_TYPE_NOT_SET;
    DecMeta meta{};
    LONGLONG t = 0;
    if (SUCCEEDED(sample->GetSampleTime(&t))) {
        while (!inflight.empty() && inflight.front().time < t) inflight.pop_front();
    }
    if (!inflight.empty()) {
        meta = inflight.front();
        inflight.pop_front();
    }
    ComPtr<IMFMediaBuffer> buf;
    HRESULT hr = sample->GetBufferByIndex(0, &buf);
    if (FAILED(hr)) return hr;

    FrameRef frame(AllocFrame(crop_w, crop_h));
    if (!frame) return E_OUTOFMEMORY;
    ComPtr<IMFDXGIBuffer> dxgi;
    if (SUCCEEDED(buf.As(&dxgi))) {
        ComPtr<ID3D11Texture2D> tex;
        hr = dxgi->GetResource(IID_PPV_ARGS(&tex));
        if (FAILED(hr)) return hr;
        UINT sub = 0;
        dxgi->GetSubresourceIndex(&sub);
        D3D11_TEXTURE2D_DESC desc{};
        tex->GetDesc(&desc);
        if (!staging || staging_desc.Width != desc.Width || staging_desc.Height != desc.Height || staging_desc.Format != desc.Format) {
            staging.Reset();
            D3D11_TEXTURE2D_DESC sd{};
            sd.Width = desc.Width;
            sd.Height = desc.Height;
            sd.MipLevels = 1;
            sd.ArraySize = 1;
            sd.Format = desc.Format;
            sd.SampleDesc.Count = 1;
            sd.Usage = D3D11_USAGE_STAGING;
            sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            hr = d3d.device->CreateTexture2D(&sd, nullptr, &staging);
            if (FAILED(hr)) return hr;
            staging_desc = sd;
        }
        if (desc.Format != DXGI_FORMAT_NV12) return MF_E_INVALIDMEDIATYPE;
        if (static_cast<UINT>(crop_x + crop_w) > desc.Width || static_cast<UINT>(crop_y + crop_h) > desc.Height) return MF_E_INVALIDMEDIATYPE;
        d3d.context->CopySubresourceRegion(staging.Get(), 0, 0, 0, 0, tex.Get(), sub, nullptr);
        D3D11_MAPPED_SUBRESOURCE m{};
        hr = d3d.context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &m);
        if (FAILED(hr)) return hr;
        const auto* base = static_cast<const uint8_t*>(m.pData);
        const int32_t pitch = static_cast<int32_t>(m.RowPitch);
        CopyPlane(frame->Y(), frame->stride, base + static_cast<size_t>(crop_y) * pitch + crop_x, pitch, crop_w, crop_h);
        const uint8_t* uv = base + static_cast<size_t>(pitch) * desc.Height;
        CopyPlane(frame->UV(), frame->stride, uv + static_cast<size_t>(crop_y / 2) * pitch + crop_x, pitch, crop_w, crop_h / 2);
        d3d.context->Unmap(staging.Get(), 0);
    } else {
        BYTE* p = nullptr;
        LONG pitch = 0;
        ComPtr<IMF2DBuffer> b2;
        bool locked2d = false;
        DWORD len = 0;
        if (SUCCEEDED(buf.As(&b2)) && SUCCEEDED(b2->Lock2D(&p, &pitch))) {
            locked2d = true;
        } else {
            hr = buf->Lock(&p, nullptr, &len);
            if (FAILED(hr)) return hr;
            pitch = type_stride;
        }
        const size_t need = static_cast<size_t>(pitch) * frame_h * 3 / 2;
        if (pitch < crop_x + crop_w || (!locked2d && len < need)) {
            if (locked2d) b2->Unlock2D(); else buf->Unlock();
            return MF_E_BUFFERTOOSMALL;
        }
        CopyPlane(frame->Y(), frame->stride, p + static_cast<size_t>(crop_y) * pitch + crop_x, pitch, crop_w, crop_h);
        const uint8_t* uv = p + static_cast<size_t>(pitch) * frame_h;
        CopyPlane(frame->UV(), frame->stride, uv + static_cast<size_t>(crop_y / 2) * pitch + crop_x, pitch, crop_w, crop_h / 2);
        if (locked2d) b2->Unlock2D(); else buf->Unlock();
    }
    frame->capture_100ns = meta.capture_100ns;
    frame->sequence = meta.sequence;
    frame->origin_id = origin_id;
    frame->flags = LCM_FRAME_FLAG_DECODED;
    if (on_frame) on_frame(user, AsHandle(frame.Get()));
    return S_OK;
}

// ---------------------------------------------------------------------------
// C API
// ---------------------------------------------------------------------------
namespace {
HandleRegistry& DecHandles() {
    static HandleRegistry* r = new HandleRegistry(); // process lifetime
    return *r;
}
} // namespace

LCM_API lcm_result LCM_CALL lcm_decoder_create(uint32_t flags, uint64_t origin_id, lcm_frame_callback on_frame, void* user, lcm_decoder** out_decoder) {
    if (!out_decoder) return E_POINTER;
    *out_decoder = nullptr;
    auto* dec = new (std::nothrow) lcm_decoder();
    if (!dec) return E_OUTOFMEMORY;
    dec->flags = flags;
    dec->origin_id = origin_id;
    dec->on_frame = on_frame;
    dec->user = user;
    dec->worker.Start(L"lcm-decoder");
    const HRESULT hr = dec->worker.Invoke([dec] { return dec->Open(); });
    if (FAILED(hr)) {
        dec->worker.Stop([dec] { dec->Teardown(); });
        delete dec;
        return Fail(hr, L"decoder: no usable H.264 decoder MFT");
    }
    DecHandles().Add(dec);
    *out_decoder = dec;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_decoder_decode(lcm_decoder* decoder, const uint8_t* data, int32_t size, int64_t capture_100ns, int64_t sequence) {
    if (!decoder || !data) return E_POINTER;
    if (size <= 0 || size > 64 * 1024 * 1024) return E_INVALIDARG;
    HandleRegistry::Scope call(DecHandles(), decoder);
    if (!call) return MF_E_SHUTDOWN;
    if (!SplitAnnexB(data, static_cast<size_t>(size), decoder->nals)) {
        decoder->needs_key.store(1);
        decoder->tracker.Reset();
        lcm::SetLastErrorMessage(L"decoder: input is not an Annex-B access unit");
        return S_FALSE;
    }
    const bool idr = HasNal(decoder->nals, kNalIdr);
    const bool has_slice = idr || HasNal(decoder->nals, kNalSlice);
    const FrameNumTracker::Verdict v = decoder->tracker.Feed(decoder->nals);
    if (has_slice) {
        if (idr && v == FrameNumTracker::Verdict::Ok) {
            decoder->needs_key.store(0);
        } else if (decoder->needs_key.load() || v != FrameNumTracker::Verdict::Ok) {
            if (v != FrameNumTracker::Verdict::Ok) Trace(L"decoder: dropping AU seq %lld (frame_num verdict %d)", sequence, static_cast<int>(v));
            decoder->needs_key.store(1);
            return S_FALSE;
        }
    }
    if (decoder->queued.load() >= kMaxQueued) {
        // Worker cannot keep up: drop and resynchronise on the next IDR.
        decoder->needs_key.store(1);
        decoder->tracker.Reset();
        return S_FALSE;
    }
    decoder->queued.fetch_add(1);
    lcm_decoder* dec = decoder;
    std::vector<uint8_t> au(data, data + size);
    if (!decoder->worker.Post([dec, au = std::move(au), capture_100ns, sequence, idr, has_slice]() mutable { dec->DecodeOne(au, capture_100ns, sequence, idr, has_slice); })) {
        decoder->queued.fetch_sub(1);
        return MF_E_SHUTDOWN;
    }
    return S_OK;
}

LCM_API int32_t LCM_CALL lcm_decoder_needs_keyframe(lcm_decoder* decoder) {
    if (!decoder) return 1;
    HandleRegistry::Scope call(DecHandles(), decoder);
    if (!call) return 1;
    return decoder->needs_key.load() ? 1 : 0;
}

LCM_API lcm_result LCM_CALL lcm_decoder_get_info(lcm_decoder* decoder, lcm_codec_info* out_info) {
    if (!decoder || !out_info) return E_POINTER;
    HandleRegistry::Scope call(DecHandles(), decoder);
    if (!call) return MF_E_SHUTDOWN;
    *out_info = decoder->info; // immutable after create
    return S_OK;
}

LCM_API void LCM_CALL lcm_decoder_close(lcm_decoder* decoder) {
    if (!decoder) return;
    lcm_decoder* dec = decoder;
    if (!DecHandles().Close(dec)) return; // waits for calls in flight on other threads
    dec->worker.Stop([dec] { dec->Teardown(); });
    delete dec;
}
