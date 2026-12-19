// LanCamera virtual camera: media stream (30 fps paced NV12 sample delivery).
// Copyright (c) 2026 KotorinChunChun. MIT License.
#include "media_source.h"
#include <avrt.h>
#include <algorithm>
#include <cstring>

#pragma comment(lib, "avrt.lib")

namespace lcmvcam {

MediaStream::~MediaStream() {
    ShutdownStream();
    if (request_event_) CloseHandle(request_event_);
}

HRESULT MediaStream::RuntimeClassInitialize(IMFMediaSource* parent, IMFStreamDescriptor* sd, const std::wstring& channel) {
    if (!parent || !sd) return E_POINTER;
    HRESULT hr = MFCreateEventQueue(&queue_);
    if (FAILED(hr)) return hr;
    request_event_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!request_event_) return HRESULT_FROM_WIN32(GetLastError());
    parent_ = parent;
    sd_ = sd;
    // Default (first) media type until Start negotiates one.
    ComPtr<IMFMediaTypeHandler> handler;
    hr = sd->GetMediaTypeHandler(&handler);
    if (FAILED(hr)) return hr;
    hr = handler->GetCurrentMediaType(&current_type_);
    if (FAILED(hr)) return hr;
    hr = ValidateOutputMediaType(current_type_.Get(), &width_, &height_);
    if (FAILED(hr)) return hr;
    std::lock_guard<std::mutex> lock(provider_mutex_);
    provider_.Open(channel);
    if (!provider_.Configure(width_, height_, false)) return E_OUTOFMEMORY;
    Trace(L"stream created, shm=%s", provider_.IsOpen() ? (provider_.IsGlobal() ? L"Global" : L"Local") : L"none");
    return S_OK;
}

// ---------------------------------------------------------------------------
// Control (called by the source)
// ---------------------------------------------------------------------------
HRESULT MediaStream::StartStream(IMFMediaType* type) {
    int32_t w = 0, h = 0;
    HRESULT hr = ValidateOutputMediaType(type, &w, &h);
    if (FAILED(hr)) return hr;
    std::lock_guard<std::mutex> control(control_);
    return StartLocked(w, h, type);
}

HRESULT MediaStream::StartLocked(int32_t width, int32_t height, IMFMediaType* type) {
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (shutdown_) return MF_E_SHUTDOWN;
    }
    const bool running = IsRunning();
    if (running && (width != width_ || height != height_)) {
        // Format change requires a stop first (the source only does this via Stop/Start).
        StopWorker();
    }
    {
        std::lock_guard<std::mutex> lock(provider_mutex_);
        if (!provider_.Configure(width, height, true)) return E_OUTOFMEMORY;
    }
    if (!worker_.joinable()) {
        if (type) current_type_ = type;
        width_ = width;
        height_ = height;
        InitAllocators(current_type_.Get());
        HANDLE stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!stop) return HRESULT_FROM_WIN32(GetLastError());
        uint64_t gen = 0;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            pending_.clear();
            gen = ++generation_;
            t0_ = MFGetSystemTime();
            last_tick_ = -1;
            discontinuity_ = true;
            state_ = MF_STREAM_STATE_RUNNING;
        }
        worker_stop_ = stop;
        try {
            worker_ = std::thread([this, gen, stop] { WorkerMain(gen, stop); });
        } catch (...) {
            CloseHandle(stop);
            worker_stop_ = nullptr;
            std::lock_guard<std::mutex> lock(mutex_);
            state_ = MF_STREAM_STATE_STOPPED;
            return E_OUTOFMEMORY;
        }
    } else {
        std::lock_guard<std::mutex> lock(mutex_);
        state_ = MF_STREAM_STATE_RUNNING;
    }
    Trace(L"stream started %dx%d", width_, height_);
    return queue_->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, nullptr);
}

void MediaStream::StopWorker() {
    std::thread t;
    HANDLE stop = nullptr;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        state_ = MF_STREAM_STATE_STOPPED;
        ++generation_;
        pending_.clear();
        t = std::move(worker_);
        stop = worker_stop_;
        worker_stop_ = nullptr;
    }
    if (stop) SetEvent(stop);
    if (t.joinable()) t.join();
    if (stop) CloseHandle(stop);
}

HRESULT MediaStream::StopStream(bool send_event) {
    std::lock_guard<std::mutex> control(control_);
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (shutdown_) return MF_E_SHUTDOWN;
    }
    StopWorker();
    {
        std::lock_guard<std::mutex> lock(provider_mutex_);
        provider_.SetActive(false);
    }
    Trace(L"stream stopped: delivered=%llu new=%llu repeat=%llu placeholder=%llu skipped=%llu fallback=%llu",
          delivered_.load(), new_frames_.load(), repeats_.load(), placeholders_.load(), skipped_.load(), fallbacks_.load());
    return send_event ? queue_->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr) : S_OK;
}

void MediaStream::ShutdownStream() {
    std::lock_guard<std::mutex> control(control_);
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (shutdown_) return;
        shutdown_ = true;
    }
    StopWorker();
    {
        std::lock_guard<std::mutex> lock(provider_mutex_);
        provider_.SetActive(false);
        provider_.Close();
    }
    ComPtr<IMFMediaEventQueue> queue;
    ComPtr<IMFMediaSource> parent;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        queue = std::move(queue_);
        parent = std::move(parent_); // breaks the source <-> stream reference cycle
    }
    if (queue) queue->Shutdown();
    if (provided_allocator_) provided_allocator_->UninitializeSampleAllocator();
    if (own_allocator_) own_allocator_->UninitializeSampleAllocator();
    provided_allocator_.Reset();
    own_allocator_.Reset();
}

bool MediaStream::IsRunning() {
    std::lock_guard<std::mutex> lock(mutex_);
    return state_ == MF_STREAM_STATE_RUNNING && !shutdown_;
}

HRESULT MediaStream::SetAllocator(IUnknown* allocator) {
    std::lock_guard<std::mutex> control(control_);
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (shutdown_) return MF_E_SHUTDOWN;
    }
    if (worker_.joinable()) return MF_E_INVALIDREQUEST; // only while stopped
    ComPtr<IMFVideoSampleAllocatorEx> a;
    if (allocator) {
        const HRESULT hr = allocator->QueryInterface(IID_PPV_ARGS(&a));
        if (FAILED(hr)) return hr;
    }
    provided_allocator_ = a;
    provided_ready_ = false;
    return S_OK;
}

void MediaStream::InitAllocators(IMFMediaType* type) {
    provided_ready_ = false;
    provided_seen_.clear();
    own_seen_.clear();
    if (provided_allocator_) {
        HRESULT hr = provided_allocator_->InitializeSampleAllocator(kAllocatorPoolSize, type);
        if (FAILED(hr)) {
            provided_allocator_->UninitializeSampleAllocator();
            hr = provided_allocator_->InitializeSampleAllocator(kAllocatorPoolSize, type);
        }
        provided_ready_ = SUCCEEDED(hr);
        if (!provided_ready_) Trace(L"provided allocator init failed 0x%08X, using own", static_cast<unsigned>(hr));
    }
    if (!own_allocator_) {
        if (FAILED(MFCreateVideoSampleAllocatorEx(IID_PPV_ARGS(&own_allocator_)))) own_allocator_.Reset();
    }
    own_ready_ = false;
    if (own_allocator_) {
        own_allocator_->UninitializeSampleAllocator();
        own_ready_ = SUCCEEDED(own_allocator_->InitializeSampleAllocator(kAllocatorPoolSize, type));
    }
}

void MediaStream::GetStats(Stats* out) {
    if (!out) return;
    *out = Stats{};
    out->delivered = delivered_.load();
    out->new_frames = new_frames_.load();
    out->repeats = repeats_.load();
    out->placeholders = placeholders_.load();
    out->skipped_ticks = skipped_.load();
    out->allocator_fallbacks = fallbacks_.load();
    out->requests = requests_.load();
    out->width = width_;
    out->height = height_;
    out->uses_provided_allocator = provided_ready_ ? 1 : 0;
    out->last_error = last_error_.load();
    std::lock_guard<std::mutex> lock(provider_mutex_);
    out->shm_open = provider_.IsOpen() ? 1 : 0;
    out->shm_global = provider_.IsGlobal() ? 1 : 0;
}

// ---------------------------------------------------------------------------
// Delivery thread
// ---------------------------------------------------------------------------
void MediaStream::WorkerMain(uint64_t generation, HANDLE stop_event) {
    (void)CoInitializeEx(nullptr, COINIT_MULTITHREADED); // MF objects are free-threaded; balanced below
    DWORD task_index = 0;
    HANDLE avrt = AvSetMmThreadCharacteristicsW(L"Capture", &task_index);
    HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (!timer) timer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
    for (;;) {
        bool have_request = false;
        int64_t t0 = 0, last = -1;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            if (generation != generation_ || shutdown_) break;
            have_request = !pending_.empty() && state_ == MF_STREAM_STATE_RUNNING;
            t0 = t0_;
            last = last_tick_;
        }
        if (!have_request) {
            // Idle: wait for a request; wake periodically to keep the consumer heartbeat fresh.
            HANDLE hs[2] = {stop_event, request_event_};
            const DWORD w = WaitForMultipleObjects(2, hs, FALSE, 250);
            if (w == WAIT_OBJECT_0) break;
            std::lock_guard<std::mutex> lock(provider_mutex_);
            provider_.Heartbeat();
            continue;
        }
        const int64_t now = MFGetSystemTime();
        const int64_t tick = (now - t0) / kFrameDuration100ns;
        if (tick <= last) {
            // Next tick not reached yet: sleep until t0 + (last + 1) * duration.
            const int64_t due = t0 + (last + 1) * kFrameDuration100ns;
            LARGE_INTEGER rel;
            rel.QuadPart = -(due - now); // negative = relative, 100 ns units
            if (timer && SetWaitableTimer(timer, &rel, 0, nullptr, nullptr, FALSE)) {
                HANDLE hs[2] = {stop_event, timer};
                if (WaitForMultipleObjects(2, hs, FALSE, 1000) == WAIT_OBJECT_0) break;
            } else {
                const DWORD ms = static_cast<DWORD>((due - now + 9999) / 10000);
                if (WaitForSingleObject(stop_event, ms) == WAIT_OBJECT_0) break;
            }
            continue;
        }
        // Produce the image for this tick (outside the stream lock).
        TickImage img;
        bool ok = false;
        {
            std::lock_guard<std::mutex> plock(provider_mutex_);
            ok = provider_.Next(&img);
            ComPtr<IMFSample> sample;
            HRESULT hr = ok ? AllocateSample(&sample) : E_FAIL;
            if (SUCCEEDED(hr)) hr = FillSample(sample.Get(), img);
            if (SUCCEEDED(hr)) {
                sample->SetSampleTime(t0 + tick * kFrameDuration100ns);
                sample->SetSampleDuration(kFrameDuration100ns);
                sample->SetUINT32(MFSampleExtension_CleanPoint, TRUE);
                sample->SetUINT32(LCM_VCAM_SAMPLE_KIND, img.kind);
                sample->SetUINT64(LCM_VCAM_SAMPLE_FRAME_SEQUENCE, static_cast<UINT64>(img.frame_sequence));
                sample->SetUINT64(LCM_VCAM_SAMPLE_CAPTURE_100NS, static_cast<UINT64>(img.capture_100ns));
            }
            // Deliver (or drop when stopped meanwhile).
            ComPtr<IMFMediaEventQueue> queue;
            Pending req;
            {
                std::lock_guard<std::mutex> lock(mutex_);
                if (generation != generation_ || shutdown_ || state_ != MF_STREAM_STATE_RUNNING || pending_.empty()) continue;
                if (last_tick_ >= 0 && tick > last_tick_ + 1) skipped_.fetch_add(static_cast<uint64_t>(tick - last_tick_ - 1));
                last_tick_ = tick;
                if (FAILED(hr)) {
                    last_error_.store(hr);
                    // Keep the request and retry at the next tick; after ~1 s of failures report MEError.
                    if (++consecutive_failures_ < 30) continue;
                    consecutive_failures_ = 0;
                    queue = queue_;
                } else {
                    consecutive_failures_ = 0;
                    req = std::move(pending_.front());
                    pending_.pop_front();
                    queue = queue_;
                    if (discontinuity_) {
                        sample->SetUINT32(MFSampleExtension_Discontinuity, TRUE);
                        discontinuity_ = false;
                    }
                }
            }
            if (FAILED(hr)) {
                last_error_.store(hr);
                Trace(L"sample creation failed 0x%08X", static_cast<unsigned>(hr));
                if (queue) queue->QueueEventParamVar(MEError, GUID_NULL, hr, nullptr);
                continue;
            }
            if (req.token) sample->SetUnknown(MFSampleExtension_Token, req.token.Get());
            if (queue && SUCCEEDED(queue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, sample.Get()))) {
                delivered_.fetch_add(1);
                if (img.kind == kSampleNewFrame) new_frames_.fetch_add(1);
                else if (img.kind == kSampleRepeat) repeats_.fetch_add(1);
                else placeholders_.fetch_add(1);
            }
        }
    }
    if (timer) CloseHandle(timer);
    if (avrt) AvRevertMmThreadCharacteristics(avrt);
    CoUninitialize();
}

// Takes a sample from the pool only if that cannot block: AllocateSample on an
// exhausted IMFVideoSampleAllocatorEx waits ~1 s before failing with
// MF_E_SAMPLEALLOCATOR_EMPTY, which would stall the 30 fps clock.
static bool TryPool(IMFVideoSampleAllocatorEx* a, std::vector<IMFSample*>& seen, IMFSample** out) {
    if (seen.size() >= kAllocatorPoolSize) {
        ComPtr<IMFVideoSampleAllocatorCallback> cb;
        if (FAILED(a->QueryInterface(IID_PPV_ARGS(&cb)))) return false; // cannot tell: never risk blocking
        LONG free_count = 0;
        if (FAILED(cb->GetFreeSampleCount(&free_count)) || free_count <= 0) return false;
    }
    if (FAILED(a->AllocateSample(out))) return false;
    if (std::find(seen.begin(), seen.end(), *out) == seen.end()) {
        try {
            seen.push_back(*out);
        } catch (...) {
        }
    }
    return true;
}

HRESULT MediaStream::AllocateSample(IMFSample** out) {
    *out = nullptr;
    if (provided_ready_ && TryPool(provided_allocator_.Get(), provided_seen_, out)) return S_OK;
    if (own_ready_ && TryPool(own_allocator_.Get(), own_seen_, out)) return S_OK;
    // Pool empty (client holds many samples) or no allocator: plain system-memory sample.
    fallbacks_.fetch_add(1);
    ComPtr<IMFSample> sample;
    HRESULT hr = MFCreateSample(&sample);
    if (FAILED(hr)) return hr;
    ComPtr<IMFMediaBuffer> buffer;
    hr = MFCreate2DMediaBuffer(static_cast<DWORD>(width_), static_cast<DWORD>(height_), MFVideoFormat_NV12.Data1, FALSE, &buffer);
    if (FAILED(hr)) return hr;
    hr = sample->AddBuffer(buffer.Get());
    if (FAILED(hr)) return hr;
    *out = sample.Detach();
    return S_OK;
}

HRESULT MediaStream::FillSample(IMFSample* sample, const TickImage& img) {
    if (!img.nv12) return E_UNEXPECTED;
    const int32_t w = width_, h = height_;
    const size_t tight = static_cast<size_t>(w) * h * 3 / 2;
    ComPtr<IMFMediaBuffer> buffer;
    HRESULT hr = sample->GetBufferByIndex(0, &buffer);
    if (FAILED(hr)) return hr;
    ComPtr<IMF2DBuffer2> b2;
    if (SUCCEEDED(buffer.As(&b2))) {
        BYTE* scan0 = nullptr;
        BYTE* start = nullptr;
        LONG pitch = 0;
        DWORD len = 0;
        hr = b2->Lock2DSize(MF2DBuffer_LockFlags_Write, &scan0, &pitch, &start, &len);
        if (FAILED(hr)) return hr;
        const size_t offset = static_cast<size_t>(scan0 - start);
        if (pitch < w || offset + static_cast<size_t>(pitch) * h * 3 / 2 > len) {
            b2->Unlock2D();
            return MF_E_BUFFERTOOSMALL;
        }
        const uint8_t* src = img.nv12;
        for (int32_t r = 0; r < h; ++r) std::memcpy(scan0 + static_cast<size_t>(r) * pitch, src + static_cast<size_t>(r) * w, w);
        BYTE* uv = scan0 + static_cast<size_t>(pitch) * h;
        const uint8_t* suv = src + static_cast<size_t>(w) * h;
        for (int32_t r = 0; r < h / 2; ++r) std::memcpy(uv + static_cast<size_t>(r) * pitch, suv + static_cast<size_t>(r) * w, w);
        b2->Unlock2D();
        DWORD contiguous = 0;
        if (SUCCEEDED(b2->GetContiguousLength(&contiguous))) buffer->SetCurrentLength(contiguous);
        return S_OK;
    }
    BYTE* p = nullptr;
    DWORD max_len = 0;
    hr = buffer->Lock(&p, &max_len, nullptr);
    if (FAILED(hr)) return hr;
    if (max_len < tight) {
        buffer->Unlock();
        return MF_E_BUFFERTOOSMALL;
    }
    std::memcpy(p, img.nv12, tight);
    buffer->Unlock();
    return buffer->SetCurrentLength(static_cast<DWORD>(tight));
}

// ---------------------------------------------------------------------------
// IMFMediaEventGenerator
// ---------------------------------------------------------------------------
#define LCM_STREAM_QUEUE_OR_SHUTDOWN(q)              \
    ComPtr<IMFMediaEventQueue> q;                    \
    {                                                \
        std::lock_guard<std::mutex> lock_(mutex_);   \
        if (shutdown_ || !queue_) return MF_E_SHUTDOWN; \
        q = queue_;                                  \
    }

IFACEMETHODIMP MediaStream::GetEvent(DWORD flags, IMFMediaEvent** event) {
    LCM_STREAM_QUEUE_OR_SHUTDOWN(q);
    return q->GetEvent(flags, event); // may block: never call with the lock held
}
IFACEMETHODIMP MediaStream::BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) {
    LCM_STREAM_QUEUE_OR_SHUTDOWN(q);
    return q->BeginGetEvent(callback, state);
}
IFACEMETHODIMP MediaStream::EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) {
    LCM_STREAM_QUEUE_OR_SHUTDOWN(q);
    return q->EndGetEvent(result, event);
}
IFACEMETHODIMP MediaStream::QueueEvent(MediaEventType met, REFGUID ext, HRESULT status, const PROPVARIANT* pv) {
    LCM_STREAM_QUEUE_OR_SHUTDOWN(q);
    return q->QueueEventParamVar(met, ext, status, pv);
}

// ---------------------------------------------------------------------------
// IMFMediaStream / IMFMediaStream2
// ---------------------------------------------------------------------------
IFACEMETHODIMP MediaStream::GetMediaSource(IMFMediaSource** source) {
    if (!source) return E_POINTER;
    *source = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_ || !parent_) return MF_E_SHUTDOWN;
    return parent_.CopyTo(source);
}

IFACEMETHODIMP MediaStream::GetStreamDescriptor(IMFStreamDescriptor** sd) {
    if (!sd) return E_POINTER;
    *sd = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    return sd_.CopyTo(sd);
}

IFACEMETHODIMP MediaStream::RequestSample(IUnknown* token) {
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    if (state_ != MF_STREAM_STATE_RUNNING) return MF_E_MEDIA_SOURCE_WRONGSTATE;
    if (pending_.size() >= 64) return MF_E_NOTACCEPTING; // a sane client never queues this many
    try {
        pending_.push_back(Pending{token});
    } catch (...) {
        return E_OUTOFMEMORY;
    }
    requests_.fetch_add(1);
    SetEvent(request_event_);
    return S_OK;
}

IFACEMETHODIMP MediaStream::SetStreamState(MF_STREAM_STATE state) {
    switch (state) {
    case MF_STREAM_STATE_RUNNING: {
        std::lock_guard<std::mutex> control(control_);
        return StartLocked(width_, height_, nullptr);
    }
    case MF_STREAM_STATE_STOPPED:
        return StopStream(true);
    case MF_STREAM_STATE_PAUSED: {
        // Live source: paused = no delivery, pending requests dropped, worker kept.
        std::lock_guard<std::mutex> lock(mutex_);
        if (shutdown_) return MF_E_SHUTDOWN;
        if (state_ != MF_STREAM_STATE_RUNNING) return MF_E_INVALID_STATE_TRANSITION;
        state_ = MF_STREAM_STATE_PAUSED;
        pending_.clear();
        return S_OK;
    }
    default:
        return E_INVALIDARG;
    }
}

IFACEMETHODIMP MediaStream::GetStreamState(MF_STREAM_STATE* state) {
    if (!state) return E_POINTER;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    *state = state_;
    return S_OK;
}

// ---------------------------------------------------------------------------
// IKsControl: no camera controls are exposed.
// ---------------------------------------------------------------------------
IFACEMETHODIMP MediaStream::KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG* returned) {
    if (returned) *returned = 0;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}
IFACEMETHODIMP MediaStream::KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG* returned) {
    if (returned) *returned = 0;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}
IFACEMETHODIMP MediaStream::KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG* returned) {
    if (returned) *returned = 0;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

} // namespace lcmvcam
