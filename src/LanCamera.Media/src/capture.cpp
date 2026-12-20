// Camera capture (Media Foundation async source reader, low latency, NV12 output).
// Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Design:
//  * One worker thread per capture owns the session (open / wait / close / back-off).
//  * IMFSourceReader runs in async mode; OnReadSample re-arms the next read first,
//    then copies the NV12 image (respecting pitch, coded height and aperture) into
//    an lcm frame and calls the user's frame callback.
//  * Teardown detaches the reader callback under its lock, so once the session is
//    closed no user frame callback can run; close() joins the worker.
//  * Errors are classified (IN_USE / ACCESS_DENIED / REMOVED / FAILED) and the same
//    device id is reopened with exponential back-off 250 ms .. 4 s. A removed device
//    is only reopened after it is enumerated again (CM notification or 4 s poll).
//    The capture never switches to another device.
#include "common.h"
#include "cap_internal.h"
#include "cap_d3d.h"
#include "cap_device_classify.h"
#include <cfgmgr32.h>
#include <d3d11.h>
#include <ks.h>
#include <ksmedia.h>
#include <ksproxy.h>
#include <mferror.h>
#include <mfreadwrite.h>
#include <wrl/implements.h>
#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <cwchar>
#include <deque>
#include <mutex>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace lcm::cap {
class ReaderCallback;
}

struct lcm_capture {
    // Immutable after open.
    std::wstring device_id;
    lcm_capture_config config{};
    lcm_frame_callback on_frame = nullptr;
    lcm_status_callback on_status = nullptr;
    void* user = nullptr;
    int path_mode = 0;              // 0 auto, 1 cpu, 2 d3d (LCM_CAPTURE_PATH)
    bool use_d3d = false;           // decided per session
    bool trace = false;

    std::thread worker;

    // Shared state (guarded by m).
    std::mutex m;
    std::condition_variable cv;
    bool stop = false;
    bool arrival = false;           // a capture device interface arrived
    bool own_removed = false;       // our device interface was removed
    HRESULT session_error = S_OK;   // set by callbacks when the session failed
    bool session_failed = false;
    bool ptz_pending = false;
    bool ptz_busy = false;
    uint64_t ptz_id = 0;
    int ptz_axis = 0, ptz_step = 0;
    HRESULT ptz_result = E_PENDING;
    int64_t last_frame_100ns = 0;
    int64_t session_frames = 0;
    lcm_capture_stats stats{};
    std::vector<lcm_format> formats; // candidates offered in the current / last session
    std::deque<int64_t> arrivals;   // arrival times over the last ~2 s
    int last_reported_state = -1;
    HRESULT last_reported_hr = S_OK;

    // Session (worker thread; callback reads geometry while attached).
    ComPtr<IMFMediaSource> source;
    ComPtr<IMFSourceReader> reader;
    ComPtr<lcm::cap::ReaderCallback> callback;
    ComPtr<ID3D11Device> d3d;
    ComPtr<ID3D11DeviceContext> d3d_ctx;
    ComPtr<IMFDXGIDeviceManager> dxgi_manager;
    UINT dxgi_token = 0;

    // Output geometry (written before the first ReadSample / on type change, read in callback).
    UINT32 coded_w = 0, coded_h = 0;
    MFVideoArea aperture{};
    LONG default_stride = 0;
    int32_t requested_w = 0, requested_h = 0;
    double nominal_interval_100ns = 0;
    LONGLONG last_ts = -1;
    int64_t sequence = 0;           // continues across reopen
    // Trace accumulators (callback thread).
    double trace_copy_ms = 0;
    double trace_lat_ms = 0;
    int64_t trace_lat_n = 0;
    int64_t trace_frames = 0;
    std::wstring trace_mfts;

    HCMNOTIFICATION notify = nullptr;
};

namespace lcm::cap {

using namespace Microsoft::WRL;

class ReaderCallback : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IMFSourceReaderCallback> {
public:
    explicit ReaderCallback(lcm_capture* owner) : owner_(owner) { flushed_ = CreateEventW(nullptr, TRUE, FALSE, nullptr); }
    ~ReaderCallback() override { if (flushed_) CloseHandle(flushed_); }
    ReaderCallback(const ReaderCallback&) = delete;
    ReaderCallback& operator=(const ReaderCallback&) = delete;

    STDMETHODIMP OnReadSample(HRESULT hr, DWORD stream, DWORD flags, LONGLONG ts, IMFSample* sample) override;
    STDMETHODIMP OnFlush(DWORD) override {
        SetEvent(flushed_);
        return S_OK;
    }
    STDMETHODIMP OnEvent(DWORD, IMFMediaEvent* ev) override;

    // After Detach returns no callback touches the owner (waits for a running one).
    void Detach() {
        std::lock_guard<std::mutex> lock(mutex_);
        owner_ = nullptr;
    }
    HANDLE FlushedEvent() const { return flushed_; }

private:
    std::mutex mutex_;
    lcm_capture* owner_;
    HANDLE flushed_ = nullptr;
};

static void SignalSessionError(lcm_capture* c, HRESULT hr) {
    std::lock_guard<std::mutex> lock(c->m);
    if (!c->session_failed) {
        c->session_failed = true;
        c->session_error = FAILED(hr) ? hr : E_FAIL;
    }
    c->cv.notify_all();
}

static void UpdateOutputGeometry(lcm_capture* c) {
    ComPtr<IMFMediaType> mt;
    if (FAILED(c->reader->GetCurrentMediaType(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), &mt))) return;
    MFGetAttributeSize(mt.Get(), MF_MT_FRAME_SIZE, &c->coded_w, &c->coded_h);
    MFVideoArea area{};
    UINT32 size = 0;
    if (SUCCEEDED(mt->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area), &size)) && size == sizeof(area) &&
        area.Area.cx > 0 && area.Area.cy > 0) {
        c->aperture = area;
    } else {
        c->aperture = {};
        c->aperture.Area.cx = static_cast<LONG>(c->coded_w);
        c->aperture.Area.cy = static_cast<LONG>(c->coded_h);
    }
    UINT32 stride = 0;
    if (SUCCEEDED(mt->GetUINT32(MF_MT_DEFAULT_STRIDE, &stride))) c->default_stride = static_cast<LONG>(stride);
    else c->default_stride = static_cast<LONG>(c->coded_w);
}

// Copies an NV12 sample into a new lcm frame. Returns nullptr on failure.
static Frame* CopySample(lcm_capture* c, IMFSample* sample) {
    ComPtr<IMFMediaBuffer> buf;
    DWORD count = 0;
    sample->GetBufferCount(&count);
    if (count == 1) {
        if (FAILED(sample->GetBufferByIndex(0, &buf))) return nullptr;
    } else if (FAILED(sample->ConvertToContiguousBuffer(&buf))) {
        return nullptr;
    }
    const LONG ox = c->aperture.OffsetX.value & ~1, oy = c->aperture.OffsetY.value & ~1;
    const int32_t w = static_cast<int32_t>(c->aperture.Area.cx) & ~1, h = static_cast<int32_t>(c->aperture.Area.cy) & ~1;
    const LONG coded_h = static_cast<LONG>(c->coded_h);
    if (w <= 0 || h <= 0 || ox + w > static_cast<LONG>(c->coded_w) || oy + h > coded_h) return nullptr;

    BYTE* scan0 = nullptr;
    LONG pitch = 0;
    bool locked2d = false;
    BYTE* plain = nullptr;
    DWORD max_len = 0, cur_len = 0;
    ComPtr<IMF2DBuffer> b2d;
    if (SUCCEEDED(buf.As(&b2d)) && SUCCEEDED(b2d->Lock2D(&scan0, &pitch))) {
        locked2d = true;
    } else if (SUCCEEDED(buf->Lock(&plain, &max_len, &cur_len))) {
        pitch = c->default_stride;
        scan0 = plain;
        if (pitch <= 0 || static_cast<uint64_t>(cur_len) < static_cast<uint64_t>(pitch) * static_cast<uint64_t>(coded_h) * 3 / 2) {
            buf->Unlock();
            return nullptr;
        }
    } else {
        return nullptr;
    }
    Frame* f = nullptr;
    if (pitch >= w) {
        f = AllocFrameUninit(w, h);
        if (f) {
            for (int32_t r = 0; r < h; ++r)
                memcpy(f->Y() + static_cast<size_t>(r) * f->stride, scan0 + static_cast<size_t>(oy + r) * pitch + ox, static_cast<size_t>(w));
            const BYTE* uv = scan0 + static_cast<size_t>(pitch) * coded_h;
            for (int32_t r = 0; r < h / 2; ++r)
                memcpy(f->UV() + static_cast<size_t>(r) * f->stride, uv + static_cast<size_t>(oy / 2 + r) * pitch + ox, static_cast<size_t>(w));
        }
    }
    if (locked2d) b2d->Unlock2D();
    else buf->Unlock();
    return f;
}

STDMETHODIMP ReaderCallback::OnReadSample(HRESULT hr, DWORD, DWORD flags, LONGLONG ts, IMFSample* sample) {
    std::lock_guard<std::mutex> lock(mutex_);
    lcm_capture* c = owner_;
    if (!c) return S_OK;
    const int64_t arrival = Now100ns();
    if (FAILED(hr)) {
        SignalSessionError(c, hr);
        return S_OK;
    }
    if (flags & MF_SOURCE_READERF_ERROR) {
        SignalSessionError(c, E_FAIL);
        return S_OK;
    }
    if (flags & MF_SOURCE_READERF_ENDOFSTREAM) {
        SignalSessionError(c, MF_E_END_OF_STREAM);
        return S_OK;
    }
    if (flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) UpdateOutputGeometry(c);
    // Re-arm first so the pipeline keeps flowing while we copy.
    const HRESULT next = c->reader->ReadSample(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0, nullptr, nullptr, nullptr, nullptr);
    if (FAILED(next)) SignalSessionError(c, next);

    int64_t dropped = 0;
    if (flags & MF_SOURCE_READERF_STREAMTICK) ++dropped;
    if (!sample) {
        if (dropped) {
            std::lock_guard<std::mutex> l2(c->m);
            c->stats.frames_dropped += dropped;
        }
        return S_OK;
    }
    if (c->last_ts >= 0 && c->nominal_interval_100ns > 0) {
        const double gap = static_cast<double>(ts - c->last_ts) / c->nominal_interval_100ns;
        if (gap > 1.5) dropped += static_cast<int64_t>(gap + 0.5) - 1;
    }
    c->last_ts = ts;

    // Capture time: the device QPC timestamp when it is plausible, else arrival time.
    int64_t capture_time = arrival;
    UINT64 dev_ts = 0;
    if (SUCCEEDED(sample->GetUINT64(MFSampleExtension_DeviceTimestamp, &dev_ts))) {
        const int64_t lat = arrival - static_cast<int64_t>(dev_ts);
        if (lat >= 0 && lat < 10'000'000) {
            capture_time = static_cast<int64_t>(dev_ts);
            c->trace_lat_ms += lat / 10000.0;
            ++c->trace_lat_n;
        }
    }

    const int64_t t0 = Now100ns();
    Frame* f = CopySample(c, sample);
    c->trace_copy_ms += (Now100ns() - t0) / 10000.0;
    ++c->trace_frames;
    if (!f) {
        std::lock_guard<std::mutex> l2(c->m);
        c->stats.frames_dropped += dropped + 1;
        return S_OK;
    }
    f->capture_100ns = capture_time;
    f->sequence = c->sequence++;
    f->origin_id = c->config.origin_id;
    f->flags = LCM_FRAME_FLAG_PHYSICAL_CAPTURE;
    if (f->width < c->requested_w || f->height < c->requested_h) f->flags |= LCM_FRAME_FLAG_UPSCALED_SOURCE;
    {
        std::lock_guard<std::mutex> l2(c->m);
        c->stats.frames_delivered++;
        c->stats.frames_dropped += dropped;
        c->stats.width = f->width;
        c->stats.height = f->height;
        c->last_frame_100ns = arrival;
        c->session_frames++;
        c->arrivals.push_back(arrival);
        while (c->arrivals.size() > 2 && arrival - c->arrivals.front() > 20'000'000) c->arrivals.pop_front();
        if (c->arrivals.size() >= 2) {
            const double span = static_cast<double>(c->arrivals.back() - c->arrivals.front()) / 1e7;
            c->stats.measured_fps = span > 0 ? (c->arrivals.size() - 1) / span : 0.0;
        }
        if (c->session_frames == 1) c->cv.notify_all();
    }
    if (c->on_frame) c->on_frame(c->user, AsHandle(f));
    lcm_frame_release(AsHandle(f));
    return S_OK;
}

STDMETHODIMP ReaderCallback::OnEvent(DWORD, IMFMediaEvent* ev) {
    std::lock_guard<std::mutex> lock(mutex_);
    lcm_capture* c = owner_;
    if (!c || !ev) return S_OK;
    MediaEventType type = MEUnknown;
    ev->GetType(&type);
    HRESULT status = S_OK;
    ev->GetStatus(&status);
    if (type == MEVideoCaptureDeviceRemoved) SignalSessionError(c, MF_E_VIDEO_RECORDING_DEVICE_INVALIDATED);
    else if (type == MEVideoCaptureDevicePreempted) SignalSessionError(c, MF_E_VIDEO_RECORDING_DEVICE_PREEMPTED);
    else if (type == MEError || FAILED(status)) SignalSessionError(c, FAILED(status) ? status : E_FAIL);
    return S_OK;
}

// ---------------------------------------------------------------------------

static int ClassifyError(HRESULT hr, const wchar_t* id) {
    if (hr == E_ACCESSDENIED) return LCM_CAPTURE_STATE_ACCESS_DENIED;
    if (!DevicePresent(id)) return LCM_CAPTURE_STATE_REMOVED;
    switch (hr) {
    case MF_E_VIDEO_RECORDING_DEVICE_PREEMPTED:
    case MF_E_HW_MFT_FAILED_START_STREAMING: // typical when another app holds the camera exclusively
    case MF_E_VIDEO_DEVICE_LOCKED:
    case HRESULT_FROM_WIN32(ERROR_SHARING_VIOLATION):
    case HRESULT_FROM_WIN32(ERROR_BUSY):
    case HRESULT_FROM_WIN32(ERROR_DEVICE_IN_USE):
        return LCM_CAPTURE_STATE_IN_USE;
    case MF_E_VIDEO_RECORDING_DEVICE_INVALIDATED:
    case HRESULT_FROM_WIN32(ERROR_DEVICE_NOT_CONNECTED):
    case HRESULT_FROM_WIN32(ERROR_DEVICE_REMOVED):
    case HRESULT_FROM_WIN32(ERROR_DEV_NOT_EXIST):
    case HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND):
    case HRESULT_FROM_WIN32(ERROR_GEN_FAILURE):
        return LCM_CAPTURE_STATE_REMOVED;
    default:
        return LCM_CAPTURE_STATE_FAILED;
    }
}

static void ReportState(lcm_capture* c, int state, HRESULT hr) {
    {
        std::lock_guard<std::mutex> lock(c->m);
        c->stats.state = state;
        if (c->last_reported_state == state && c->last_reported_hr == hr) return;
        c->last_reported_state = state;
        c->last_reported_hr = hr;
    }
    if (c->on_status) c->on_status(c->user, state, hr);
}

static DWORD CALLBACK OnDeviceNotification(HCMNOTIFICATION, PVOID ctx, CM_NOTIFY_ACTION action, PCM_NOTIFY_EVENT_DATA data, DWORD) {
    auto* c = static_cast<lcm_capture*>(ctx);
    if (action == CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL) {
        std::lock_guard<std::mutex> lock(c->m);
        c->arrival = true;
        c->cv.notify_all();
    } else if (action == CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL && data &&
               _wcsicmp(data->u.DeviceInterface.SymbolicLink, c->device_id.c_str()) == 0) {
        std::lock_guard<std::mutex> lock(c->m);
        c->own_removed = true;
        if (!c->session_failed) {
            c->session_failed = true;
            c->session_error = MF_E_VIDEO_RECORDING_DEVICE_INVALIDATED;
        }
        c->cv.notify_all();
    }
    return ERROR_SUCCESS;
}

static void RegisterNotification(lcm_capture* c) {
    // Interface class from the "#{guid}" part of the link; KSCATEGORY_VIDEO_CAMERA by default.
    GUID cls = KSCATEGORY_VIDEO_CAMERA;
    const size_t open = c->device_id.find(L"#{");
    if (open != std::wstring::npos && c->device_id.size() >= open + 39) {
        const std::wstring g = c->device_id.substr(open + 1, 38);
        GUID parsed{};
        if (SUCCEEDED(CLSIDFromString(g.c_str(), &parsed))) cls = parsed;
    }
    CM_NOTIFY_FILTER filter{};
    filter.cbSize = sizeof(filter);
    filter.FilterType = CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE;
    filter.u.DeviceInterface.ClassGuid = cls;
    if (CM_Register_Notification(&filter, c, OnDeviceNotification, &c->notify) != CR_SUCCESS) c->notify = nullptr;
}

static void CloseSession(lcm_capture* c) {
    const int64_t t0 = Now100ns();
    if (c->callback) c->callback->Detach();
    if (c->reader && c->callback) {
        ResetEvent(c->callback->FlushedEvent());
        if (SUCCEEDED(c->reader->Flush(static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS))))
            WaitForSingleObject(c->callback->FlushedEvent(), 1000);
    }
    const int64_t t1 = Now100ns();
    if (c->source) c->source->Shutdown();
    const int64_t t2 = Now100ns();
    if (c->trace && c->trace_frames > 0) {
        std::fwprintf(stderr, L"[capture] path=%ls frames=%lld copy_avg_ms=%.3f devts_latency_avg_ms=%.3f (n=%lld) flush_ms=%.1f shutdown_ms=%.1f mfts=%ls\n",
                      c->use_d3d ? L"d3d" : L"cpu", static_cast<long long>(c->trace_frames), c->trace_copy_ms / c->trace_frames,
                      c->trace_lat_n ? c->trace_lat_ms / c->trace_lat_n : -1.0, static_cast<long long>(c->trace_lat_n),
                      (t1 - t0) / 1e4, (t2 - t1) / 1e4, c->trace_mfts.c_str());
    }
    c->trace_frames = 0;
    c->reader.Reset();
    c->source.Reset();
    c->callback.Reset();
}

static void InspectTransforms(lcm_capture* c, bool native_compressed) {
    ComPtr<IMFSourceReaderEx> ex;
    int32_t hw = 0;
    c->trace_mfts.clear();
    if (SUCCEEDED(c->reader.As(&ex))) {
        for (DWORD i = 0;; ++i) {
            GUID category{};
            ComPtr<IMFTransform> mft;
            if (FAILED(ex->GetTransformForStream(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), i, &category, &mft))) break;
            ComPtr<IMFAttributes> attrs;
            bool is_hw = false;
            std::wstring name = L"?";
            if (mft && SUCCEEDED(mft->GetAttributes(&attrs)) && attrs) {
                UINT32 len = 0;
                is_hw = SUCCEEDED(attrs->GetStringLength(MFT_ENUM_HARDWARE_URL_Attribute, &len));
                WCHAR* s = nullptr;
                if (SUCCEEDED(attrs->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &s, &len)) && s) {
                    name = s;
                    CoTaskMemFree(s);
                }
            }
            if (category == MFT_CATEGORY_VIDEO_DECODER && is_hw) hw = 1;
            c->trace_mfts += (category == MFT_CATEGORY_VIDEO_DECODER ? L"[dec" : L"[mft");
            c->trace_mfts += is_hw ? L",hw]" : L",sw]";
            c->trace_mfts += name + L" ";
        }
    }
    std::lock_guard<std::mutex> lock(c->m);
    c->stats.hw_decode = native_compressed ? hw : 0;
}

static HRESULT EnsureD3D(lcm_capture* c) {
    if (c->dxgi_manager) return S_OK;
    HRESULT hr = CreateHardwareDevice(c->d3d, c->d3d_ctx, nullptr);
    if (FAILED(hr)) return hr;
    hr = MFCreateDXGIDeviceManager(&c->dxgi_token, &c->dxgi_manager);
    if (SUCCEEDED(hr)) hr = c->dxgi_manager->ResetDevice(c->d3d.Get(), c->dxgi_token);
    if (FAILED(hr)) c->dxgi_manager.Reset();
    return hr;
}

static HRESULT OpenSession(lcm_capture* c) {
    {
        std::lock_guard<std::mutex> lock(c->m);
        c->session_failed = false;
        c->session_error = S_OK;
        c->session_frames = 0;
        c->own_removed = false;
        c->arrivals.clear();
    }
    HRESULT hr = CreateDeviceSource(c->device_id.c_str(), c->source);
    if (FAILED(hr)) return hr;

    std::vector<lcm_format> formats;
    hr = ReadFormats(c->source.Get(), formats);
    if (FAILED(hr)) return hr;
    // The automatic choice is decided here only (ChooseFormat); callers display the reason.
    FormatChoice choice = ChooseFormat(formats.data(), static_cast<int>(formats.size()));
    if (c->config.format_index >= 0) {
        choice.pick = -1;
        choice.reason = LCM_FORMAT_REASON_NONE;
        for (size_t i = 0; i < formats.size(); ++i)
            if (formats[i].index == c->config.format_index) {
                choice.pick = static_cast<int>(i);
                choice.reason = LCM_FORMAT_REASON_EXPLICIT;
            }
    }
    {
        std::lock_guard<std::mutex> lock(c->m);
        c->formats = formats;
        c->stats.format_count = static_cast<int32_t>(formats.size());
        c->stats.format_reason = choice.reason;
        c->stats.uhd_best_fps = choice.uhd_best_fps;
        c->stats.fhd_best_fps = choice.fhd_best_fps;
        c->stats.chosen_width = choice.pick >= 0 ? formats[static_cast<size_t>(choice.pick)].width : 0;
        c->stats.chosen_height = choice.pick >= 0 ? formats[static_cast<size_t>(choice.pick)].height : 0;
    }
    if (choice.pick < 0) return MF_E_INVALIDMEDIATYPE;
    const lcm_format chosen = formats[static_cast<size_t>(choice.pick)];

    // Select the native type on the device stream.
    {
        ComPtr<IMFPresentationDescriptor> pd;
        ComPtr<IMFStreamDescriptor> sd;
        ComPtr<IMFMediaTypeHandler> handler;
        ComPtr<IMFMediaType> type;
        BOOL selected = FALSE;
        hr = c->source->CreatePresentationDescriptor(&pd);
        DWORD streams = 0;
        if (SUCCEEDED(hr)) pd->GetStreamDescriptorCount(&streams);
        for (DWORD s = 0; SUCCEEDED(hr) && s < streams; ++s) {
            sd.Reset();
            handler.Reset();
            if (FAILED(pd->GetStreamDescriptorByIndex(s, &selected, &sd)) || FAILED(sd->GetMediaTypeHandler(&handler))) continue;
            GUID major{};
            if (SUCCEEDED(handler->GetMajorType(&major)) && major == MFMediaType_Video) break;
            handler.Reset();
        }
        if (SUCCEEDED(hr) && !handler) hr = MF_E_INVALIDSTREAMNUMBER;
        if (SUCCEEDED(hr)) hr = handler->GetMediaTypeByIndex(static_cast<DWORD>(chosen.index), &type);
        if (SUCCEEDED(hr)) hr = handler->SetCurrentMediaType(type.Get());
        if (FAILED(hr)) return hr;
    }

    // Conversion path: uncompressed formats are converted on the CPU path (cheapest and
    // lowest latency, measured); compressed formats use the D3D11 path so that a hardware
    // MJPEG/H.264 decoder MFT can be used. LCM_CAPTURE_PATH=cpu|d3d overrides (tests).
    const bool compressed = chosen.subtype != LCM_FOURCC('N', 'V', '1', '2') && chosen.subtype != LCM_FOURCC('Y', 'U', 'Y', '2');
    c->use_d3d = c->path_mode == 2 || (c->path_mode == 0 && compressed);
    c->callback = Make<ReaderCallback>(c);
    if (!c->callback) return E_OUTOFMEMORY;
    ComPtr<IMFAttributes> attrs;
    hr = MFCreateAttributes(&attrs, 6);
    if (SUCCEEDED(hr)) hr = attrs->SetUnknown(MF_SOURCE_READER_ASYNC_CALLBACK, c->callback.Get());
    if (SUCCEEDED(hr)) hr = attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
    if (SUCCEEDED(hr)) hr = attrs->SetUINT32(MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, TRUE);
    if (SUCCEEDED(hr)) hr = attrs->SetUINT32(MF_SOURCE_READER_DISCONNECT_MEDIASOURCE_ON_SHUTDOWN, TRUE);
    if (SUCCEEDED(hr) && c->use_d3d && SUCCEEDED(EnsureD3D(c))) {
        hr = attrs->SetUnknown(MF_SOURCE_READER_D3D_MANAGER, c->dxgi_manager.Get());
        if (SUCCEEDED(hr)) hr = attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE);
    }
    if (SUCCEEDED(hr)) hr = MFCreateSourceReaderFromMediaSource(c->source.Get(), attrs.Get(), &c->reader);
    if (FAILED(hr)) return hr;

    const DWORD video = static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM);
    c->reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS), FALSE);
    hr = c->reader->SetStreamSelection(video, TRUE);
    ComPtr<IMFMediaType> out;
    if (SUCCEEDED(hr)) hr = MFCreateMediaType(&out);
    if (SUCCEEDED(hr)) hr = out->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = out->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    if (SUCCEEDED(hr)) hr = c->reader->SetCurrentMediaType(video, nullptr, out.Get());
    if (FAILED(hr)) return hr;

    UpdateOutputGeometry(c);
    c->requested_w = chosen.width;
    c->requested_h = chosen.height;
    c->nominal_interval_100ns = chosen.fps_num > 0 ? 1e7 * chosen.fps_den / chosen.fps_num : 0;
    c->last_ts = -1;
    c->trace_copy_ms = c->trace_lat_ms = 0;
    c->trace_lat_n = c->trace_frames = 0;
    InspectTransforms(c, compressed);
    {
        std::lock_guard<std::mutex> lock(c->m);
        c->stats.native_subtype = chosen.subtype;
        c->stats.fps_num = chosen.fps_num;
        c->stats.fps_den = chosen.fps_den;
        c->stats.width = static_cast<int32_t>(c->aperture.Area.cx) & ~1;
        c->stats.height = static_cast<int32_t>(c->aperture.Area.cy) & ~1;
        c->stats.measured_fps = 0;
    }
    return c->reader->ReadSample(video, 0, nullptr, nullptr, nullptr, nullptr);
}

// All device calls run on the capture worker. Never reopen a camera for control.
static HRESULT MoveCamera(IMFMediaSource* source, int axis, int direction) {
    ComPtr<IKsControl> control;
    HRESULT hr = source->QueryInterface(IID_PPV_ARGS(&control));
    if (FAILED(hr)) return hr;
    constexpr ULONG axes[] = {KSPROPERTY_CAMERACONTROL_PAN, KSPROPERTY_CAMERACONTROL_TILT, KSPROPERTY_CAMERACONTROL_ZOOM};
    KSPROPERTY_CAMERACONTROL_S value{};
    value.Property.Set = PROPSETID_VIDCAP_CAMERACONTROL;
    value.Property.Id = axes[axis];
    value.Property.Flags = KSPROPERTY_TYPE_BASICSUPPORT;
    struct Range {
        KSPROPERTY_DESCRIPTION desc;
        KSPROPERTY_MEMBERSHEADER members;
        KSPROPERTY_STEPPING_LONG step;
    } range{};
    ULONG bytes = 0;
    hr = control->KsProperty(&value.Property, sizeof(value), &range, sizeof(range), &bytes);
    if (FAILED(hr) || bytes < sizeof(range) || range.desc.MembersListCount == 0 ||
        range.members.MembersFlags != KSPROPERTY_MEMBER_STEPPEDRANGES ||
        range.members.MembersSize != sizeof(range.step) || range.members.MembersCount == 0 ||
        !(range.desc.AccessFlags & KSPROPERTY_TYPE_SET)) return E_NOTIMPL;
    const LONG lo = range.step.Bounds.SignedMinimum, hi = range.step.Bounds.SignedMaximum;
    const int64_t step = range.step.SteppingDelta;
    if (hi <= lo || step <= 0) return E_NOTIMPL;
    value.Property.Flags = KSPROPERTY_TYPE_GET;
    hr = control->KsProperty(&value.Property, sizeof(value), &value, sizeof(value), &bytes);
    if (FAILED(hr) || bytes < sizeof(value) || value.Value < lo || value.Value > hi) return E_NOTIMPL;
    const int64_t next = value.Value + direction * step;
    if (next < lo || next > hi) return S_FALSE;
    value.Property.Set = PROPSETID_VIDCAP_CAMERACONTROL;
    value.Property.Id = axes[axis];
    value.Property.Flags = KSPROPERTY_TYPE_SET;
    value.Value = static_cast<LONG>(next);
    value.Flags = KSPROPERTY_CAMERACONTROL_FLAGS_MANUAL;
    return control->KsProperty(&value.Property, sizeof(value), &value, sizeof(value), &bytes);
}

// Waits while the session runs. Returns S_OK when stop was requested, else the failure.
static HRESULT RunSession(lcm_capture* c) {
    const int64_t started = Now100ns();
    bool running = false;
    std::unique_lock<std::mutex> lock(c->m);
    for (;;) {
        if (c->stop) return S_OK;
        if (c->session_failed) return c->session_error;
        if (c->ptz_pending) {
            const auto axis = c->ptz_axis, step = c->ptz_step;
            const auto id = c->ptz_id;
            c->ptz_pending = false;
            lock.unlock();
            const auto result = MoveCamera(c->source.Get(), axis, step);
            lock.lock();
            if (id == c->ptz_id) c->ptz_result = result == E_PENDING ? E_FAIL : result;
            c->cv.notify_all();
            continue;
        }
        if (!running && c->session_frames > 0) {
            running = true;
            lock.unlock();
            ReportState(c, LCM_CAPTURE_STATE_RUNNING, S_OK);
            lock.lock();
            continue;
        }
        const int64_t now = Now100ns();
        // Watchdog: first frame within 10 s, then no gap longer than 3 s.
        if (!running && now - started > 100'000'000) return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        if (running && now - c->last_frame_100ns > 30'000'000) return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        c->cv.wait_for(lock, std::chrono::milliseconds(200));
    }
}

// Interruptible wait. Returns false if stop was requested.
static bool WaitFor(lcm_capture* c, int64_t ms, bool wake_on_arrival) {
    std::unique_lock<std::mutex> lock(c->m);
    if (wake_on_arrival) c->arrival = false;
    c->cv.wait_for(lock, std::chrono::milliseconds(ms), [&] { return c->stop || (wake_on_arrival && c->arrival); });
    return !c->stop;
}

static void WorkerMain(lcm_capture* c) {
    ComThread com;
    RegisterNotification(c);
    int64_t backoff_ms = 250;
    bool reopen = false;
    for (;;) {
        {
            std::lock_guard<std::mutex> lock(c->m);
            if (c->stop) break;
            if (reopen) c->stats.restarts++;
        }
        ReportState(c, LCM_CAPTURE_STATE_STARTING, S_OK);
        HRESULT hr = OpenSession(c);
        bool stable = false;
        const int64_t session_start = Now100ns();
        if (SUCCEEDED(hr)) {
            hr = RunSession(c);
            std::lock_guard<std::mutex> lock(c->m);
            if (c->ptz_pending) {
                c->ptz_pending = false;
                c->ptz_result = MF_E_SHUTDOWN;
                c->cv.notify_all();
            }
            // Back-off restarts from 250 ms only after a session that ran for >= 5 s, so two
            // apps preempting each other do not ping-pong every 250 ms.
            stable = c->session_frames > 0 && Now100ns() - session_start >= 50'000'000;
        }
        CloseSession(c);
        if (hr == S_OK) {
            std::lock_guard<std::mutex> lock(c->m);
            if (c->stop) break;
        }
        if (SUCCEEDED(hr)) hr = E_FAIL;
        if (stable) backoff_ms = 250;
        reopen = true;
        const int state = ClassifyError(hr, c->device_id.c_str());
        ReportState(c, state, hr);
        if (state == LCM_CAPTURE_STATE_REMOVED) {
            // Wait until the same device id is enumerated again (never switch devices).
            bool alive = true;
            while ((alive = WaitFor(c, 4000, true)) && !DevicePresent(c->device_id.c_str())) {}
            if (!alive) break;
            backoff_ms = 250;
            if (!WaitFor(c, 250, false)) break; // let the driver settle
        } else {
            if (!WaitFor(c, backoff_ms, false)) break;
            backoff_ms = std::min<int64_t>(backoff_ms * 2, 4000);
        }
    }
    CloseSession(c);
    if (c->notify) {
        CM_Unregister_Notification(c->notify);
        c->notify = nullptr;
    }
    c->dxgi_manager.Reset();
    c->d3d_ctx.Reset();
    c->d3d.Reset();
    ReportState(c, LCM_CAPTURE_STATE_STOPPED, S_OK);
}

} // namespace lcm::cap

using namespace lcm;

LCM_API lcm_result LCM_CALL lcm_capture_open(const wchar_t* device_id, const lcm_capture_config* config, lcm_frame_callback on_frame,
                                             lcm_status_callback on_status, void* user, struct lcm_capture** out_capture) {
    if (!out_capture) return E_POINTER;
    *out_capture = nullptr;
    if (!device_id || !*device_id || !config) return Fail(E_INVALIDARG, L"device id and config are required");
    if (wcslen(device_id) >= 512) return Fail(E_INVALIDARG, L"device id too long");
    auto* c = new (std::nothrow) lcm_capture();
    if (!c) return E_OUTOFMEMORY;
    c->device_id = device_id;
    c->config = *config;
    c->on_frame = on_frame;
    c->on_status = on_status;
    c->user = user;
    const std::wstring path = cap::GetEnvW(L"LCM_CAPTURE_PATH");
    c->path_mode = path == L"cpu" ? 1 : (path == L"d3d" ? 2 : 0);
    c->trace = !cap::GetEnvW(L"LCM_CAPTURE_TRACE").empty();
    c->stats.state = LCM_CAPTURE_STATE_STARTING;
    try {
        c->worker = std::thread(cap::WorkerMain, c);
    } catch (...) {
        delete c;
        return Fail(E_OUTOFMEMORY, L"cannot start capture thread");
    }
    *out_capture = c;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_capture_get_stats(struct lcm_capture* capture, lcm_capture_stats* out_stats) {
    if (!capture || !out_stats) return E_POINTER;
    std::lock_guard<std::mutex> lock(capture->m);
    *out_stats = capture->stats;
    // measured_fps decays to 0 when frames stop arriving.
    if (!capture->arrivals.empty() && Now100ns() - capture->arrivals.back() > 20'000'000) out_stats->measured_fps = 0;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_capture_get_formats(struct lcm_capture* capture, lcm_format* items, int32_t capacity, int32_t* count) {
    if (!capture || !count) return E_POINTER;
    if (capacity > 0 && !items) return E_POINTER;
    std::lock_guard<std::mutex> lock(capture->m);
    *count = static_cast<int32_t>(capture->formats.size());
    const size_t n = (std::min)(capture->formats.size(), static_cast<size_t>(capacity > 0 ? capacity : 0));
    for (size_t i = 0; i < n; ++i) items[i] = capture->formats[i];
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_capture_move(struct lcm_capture* c, int32_t axis, int32_t step) {
    if (!c || axis < 0 || axis > 2 || (step != -1 && step != 1)) return E_INVALIDARG;
    std::unique_lock<std::mutex> lock(c->m);
    if (c->stop || c->session_failed || c->last_reported_state != LCM_CAPTURE_STATE_RUNNING) return MF_E_SHUTDOWN;
    if (c->ptz_busy) return HRESULT_FROM_WIN32(ERROR_BUSY);
    c->ptz_busy = c->ptz_pending = true;
    ++c->ptz_id;
    c->ptz_axis = axis;
    c->ptz_step = step;
    c->ptz_result = E_PENDING;
    c->cv.notify_all();
    const bool done = c->cv.wait_for(lock, std::chrono::seconds(2), [&] { return c->ptz_result != E_PENDING || c->stop; });
    c->ptz_busy = c->ptz_pending = false;
    return done ? c->ptz_result : HRESULT_FROM_WIN32(ERROR_TIMEOUT);
}

LCM_API void LCM_CALL lcm_capture_close(struct lcm_capture* capture) {
    if (!capture) return;
    {
        std::lock_guard<std::mutex> lock(capture->m);
        capture->stop = true;
        capture->cv.notify_all();
    }
    if (capture->worker.joinable()) capture->worker.join();
    delete capture;
}
