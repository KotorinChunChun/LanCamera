// In-process test helpers for LanCamera.VirtualCamera.dll. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "vcam_test_util.h"
#include "lancamera_vcam_ids.h"
#include <algorithm>
#include <chrono>
#include <cstring>

namespace vt {

static const CLSID kClsid = LCM_VCAM_SOURCE_CLSID_INIT;
const CLSID& SourceClsid() { return kClsid; }

Dll& GetDll() {
    static Dll dll = [] {
        Dll d;
        wchar_t exe[MAX_PATH];
        GetModuleFileNameW(nullptr, exe, MAX_PATH);
        std::wstring dir(exe);
        dir.resize(dir.find_last_of(L'\\') + 1);
        d.path = dir + L"LanCamera.VirtualCamera.dll";
        d.module = LoadLibraryExW(d.path.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        if (!d.module) return d;
        auto get = [&](const char* name) { return GetProcAddress(d.module, name); };
        d.get_class_object = reinterpret_cast<decltype(d.get_class_object)>(get("DllGetClassObject"));
        d.can_unload_now = reinterpret_cast<decltype(d.can_unload_now)>(get("DllCanUnloadNow"));
        d.register_server = reinterpret_cast<decltype(d.register_server)>(get("DllRegisterServer"));
        d.unregister_server = reinterpret_cast<decltype(d.unregister_server)>(get("DllUnregisterServer"));
        d.set_channel = reinterpret_cast<PFN_LcmVcamSetChannelForTest>(get("LcmVcamSetChannelForTest"));
        d.register_hkcu = reinterpret_cast<PFN_LcmVcamRegisterForCurrentUserTest>(get("LcmVcamRegisterForCurrentUserTest"));
        d.unregister_hkcu = reinterpret_cast<PFN_LcmVcamUnregisterForCurrentUserTest>(get("LcmVcamUnregisterForCurrentUserTest"));
        return d;
    }();
    return dll;
}

std::wstring NewChannel() {
    static std::atomic<int> n{0};
    return L"LcmVcamTest." + std::to_wstring(GetCurrentProcessId()) + L"." + std::to_wstring(++n);
}

// ---------------------------------------------------------------------------
EventPump::EventPump(IMFMediaEventGenerator* g) : gen_(g) { thread_ = std::thread([this] { Run(); }); }

EventPump::~EventPump() {
    if (thread_.joinable()) thread_.join(); // ends when the generator is shut down
}

void EventPump::Run() {
    (void)CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    for (;;) {
        ComPtr<IMFMediaEvent> e;
        const HRESULT hr = gen_->GetEvent(0, &e);
        if (FAILED(hr)) {
            std::lock_guard<std::mutex> lock(mutex_);
            final_ = hr;
            ended_ = true;
            cv_.notify_all();
            break;
        }
        Rec r{};
        r.qpc_100ns = lcvcam::Now100ns();
        r.mf_time = MFGetSystemTime();
        e->GetType(&r.type);
        e->GetStatus(&r.status);
        PROPVARIANT v;
        PropVariantInit(&v);
        if (SUCCEEDED(e->GetValue(&v)) && v.vt == VT_UNKNOWN && v.punkVal) r.unk = v.punkVal;
        PropVariantClear(&v);
        std::lock_guard<std::mutex> lock(mutex_);
        history_.push_back(r.type);
        queue_.push_back(std::move(r));
        cv_.notify_all();
    }
    gen_.Reset();
    CoUninitialize();
}

bool EventPump::WaitFor(MediaEventType t, int timeout_ms, Rec* out) {
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    std::unique_lock<std::mutex> lock(mutex_);
    for (;;) {
        while (!queue_.empty()) {
            Rec r = std::move(queue_.front());
            queue_.pop_front();
            if (r.type == t) {
                if (out) *out = std::move(r);
                return true;
            }
        }
        if (ended_) return false;
        if (cv_.wait_until(lock, deadline) == std::cv_status::timeout && queue_.empty()) return false;
    }
}

bool EventPump::Next(int timeout_ms, Rec* out) {
    std::unique_lock<std::mutex> lock(mutex_);
    if (!cv_.wait_for(lock, std::chrono::milliseconds(timeout_ms), [&] { return !queue_.empty() || ended_; })) return false;
    if (queue_.empty()) return false;
    *out = std::move(queue_.front());
    queue_.pop_front();
    return true;
}

std::vector<MediaEventType> EventPump::History() {
    std::lock_guard<std::mutex> lock(mutex_);
    return history_;
}
HRESULT EventPump::FinalStatus() {
    std::lock_guard<std::mutex> lock(mutex_);
    return final_;
}
bool EventPump::Ended() {
    std::lock_guard<std::mutex> lock(mutex_);
    return ended_;
}

// ---------------------------------------------------------------------------
Harness::Harness() = default;
Harness::~Harness() { Shutdown(); }

HRESULT Harness::Create(const std::wstring& test_channel) {
    Dll& d = GetDll();
    if (!d.get_class_object || !d.set_channel) return E_FAIL;
    channel = test_channel.empty() ? NewChannel() : test_channel;
    if (!test_channel.empty() && channel.rfind(L"LanCamera.Test.Peer.", 0) != 0) return E_INVALIDARG;
    HRESULT hr = d.set_channel(channel.c_str());
    if (FAILED(hr)) return hr;
    ComPtr<IClassFactory> f;
    hr = d.get_class_object(kClsid, IID_PPV_ARGS(&f));
    if (FAILED(hr)) return hr;
    hr = f->CreateInstance(nullptr, IID_PPV_ARGS(&activate));
    if (FAILED(hr)) return hr;
    hr = activate->ActivateObject(IID_PPV_ARGS(&source));
    if (FAILED(hr)) return hr;
    source_events = new EventPump(source.Get());
    return S_OK;
}

HRESULT Harness::Start(DWORD type_index) {
    ComPtr<IMFPresentationDescriptor> pd;
    HRESULT hr = source->CreatePresentationDescriptor(&pd);
    if (FAILED(hr)) return hr;
    BOOL selected = FALSE;
    ComPtr<IMFStreamDescriptor> sd;
    hr = pd->GetStreamDescriptorByIndex(0, &selected, &sd);
    if (FAILED(hr)) return hr;
    ComPtr<IMFMediaTypeHandler> h;
    hr = sd->GetMediaTypeHandler(&h);
    if (FAILED(hr)) return hr;
    ComPtr<IMFMediaType> t;
    hr = h->GetMediaTypeByIndex(type_index, &t);
    if (FAILED(hr)) return hr;
    hr = h->SetCurrentMediaType(t.Get());
    if (FAILED(hr)) return hr;
    pd->SelectStream(0);
    PROPVARIANT start;
    PropVariantInit(&start);
    hr = source->Start(pd.Get(), &GUID_NULL, &start);
    if (FAILED(hr)) return hr;
    EventPump::Rec r;
    if (!stream) {
        if (!source_events->WaitFor(MENewStream, 2000, &r) || !r.unk) return E_FAIL;
        hr = r.unk.As(&stream);
        if (FAILED(hr)) return hr;
        stream_events = new EventPump(stream.Get());
    } else if (!source_events->WaitFor(MEUpdatedStream, 2000, &r)) {
        return E_FAIL;
    }
    if (!source_events->WaitFor(MESourceStarted, 2000)) return E_FAIL;
    if (!stream_events->WaitFor(MEStreamStarted, 2000)) return E_FAIL;
    return S_OK;
}

HRESULT Harness::Stop() {
    const HRESULT hr = source->Stop();
    if (FAILED(hr)) return hr;
    if (!stream_events->WaitFor(MEStreamStopped, 2000)) return E_FAIL;
    if (!source_events->WaitFor(MESourceStopped, 2000)) return E_FAIL;
    return S_OK;
}

HRESULT Harness::Request() { return stream->RequestSample(nullptr); }

bool Harness::WaitSample(SampleInfo* out, int timeout_ms) {
    EventPump::Rec r;
    if (!stream_events->WaitFor(MEMediaSample, timeout_ms, &r)) {
        std::printf("    (no MEMediaSample within %d ms; stream events so far %zu)\n", timeout_ms, stream_events->History().size());
        return false;
    }
    if (!r.unk) {
        std::printf("    (MEMediaSample without sample, status 0x%08X)\n", static_cast<unsigned>(r.status));
        return false;
    }
    SampleInfo s;
    if (FAILED(r.unk.As(&s.sample))) return false;
    s.sample->GetSampleTime(&s.time);
    s.sample->GetSampleDuration(&s.duration);
    UINT32 k = 0xFFFFFFFFu;
    s.sample->GetUINT32(LCM_VCAM_SAMPLE_KIND, &k);
    s.kind = k;
    s.sample->GetUINT64(LCM_VCAM_SAMPLE_FRAME_SEQUENCE, &s.frame_sequence);
    s.sample->GetUINT64(LCM_VCAM_SAMPLE_CAPTURE_100NS, &s.capture_100ns);
    s.discontinuity = MFGetAttributeUINT32(s.sample.Get(), MFSampleExtension_Discontinuity, FALSE) != 0;
    s.received_qpc = r.qpc_100ns;
    s.received_mf = r.mf_time;
    *out = std::move(s);
    return true;
}

bool Harness::GetSample(SampleInfo* out, int timeout_ms) {
    if (FAILED(Request())) return false;
    return WaitSample(out, timeout_ms);
}

lcmvcam::Stats Harness::Stats() {
    lcmvcam::Stats s{};
    ComPtr<ILcmVcamDiagnostics> d;
    if (source && SUCCEEDED(source.As(&d))) d->GetStats(&s);
    return s;
}

void Harness::Shutdown() {
    if (source) source->Shutdown();
    if (activate) activate->ShutdownObject();
    delete stream_events; // pumps end with MF_E_SHUTDOWN
    stream_events = nullptr;
    delete source_events;
    source_events = nullptr;
    stream.Reset();
    source.Reset();
    activate.Reset();
}

// ---------------------------------------------------------------------------
bool ReadNv12(IMFSample* sample, int32_t width, int32_t height, std::vector<uint8_t>* out) {
    ComPtr<IMFMediaBuffer> b;
    if (FAILED(sample->GetBufferByIndex(0, &b))) return false;
    const size_t tight = static_cast<size_t>(width) * height * 3 / 2;
    out->assign(tight, 0);
    ComPtr<IMF2DBuffer> b2;
    if (SUCCEEDED(b.As(&b2))) {
        BYTE* scan0 = nullptr;
        LONG pitch = 0;
        if (FAILED(b2->Lock2D(&scan0, &pitch))) return false;
        bool ok = pitch >= width;
        if (ok) {
            for (int32_t r = 0; r < height; ++r) std::memcpy(out->data() + static_cast<size_t>(r) * width, scan0 + static_cast<size_t>(r) * pitch, width);
            const BYTE* uv = scan0 + static_cast<size_t>(pitch) * height;
            for (int32_t r = 0; r < height / 2; ++r)
                std::memcpy(out->data() + static_cast<size_t>(width) * height + static_cast<size_t>(r) * width, uv + static_cast<size_t>(r) * pitch, width);
        }
        b2->Unlock2D();
        DWORD contiguous = 0;
        if (ok && SUCCEEDED(b2->GetContiguousLength(&contiguous))) ok = contiguous == tight;
        return ok;
    }
    BYTE* p = nullptr;
    DWORD max_len = 0, cur = 0;
    if (FAILED(b->Lock(&p, &max_len, &cur))) return false;
    const bool ok = cur == tight;
    if (ok) std::memcpy(out->data(), p, tight);
    b->Unlock();
    return ok;
}

// ---------------------------------------------------------------------------
FrameWriter::FrameWriter(const std::wstring& channel) { producer.SetChannel(channel.c_str()); }

bool FrameWriter::Open(int timeout_ms) {
    const ULONGLONG end = GetTickCount64() + static_cast<ULONGLONG>(timeout_ms);
    do {
        if (producer.EnsureOpen() == S_OK) return true;
        Sleep(20);
    } while (GetTickCount64() < end);
    return false;
}

HRESULT FrameWriter::WriteUniform(int32_t w, int32_t h, uint8_t y, int64_t seq) {
    const size_t n = static_cast<size_t>(w) * h;
    buf.resize(n * 3 / 2);
    std::memset(buf.data(), y, n);
    std::memset(buf.data() + n, 128, n / 2);
    return producer.Write(buf.data(), buf.data() + n, w, w, h, lcvcam::Now100ns(), seq, 1, 0);
}

HRESULT FrameWriter::WritePattern(int32_t w, int32_t h, int64_t seq) {
    const size_t n = static_cast<size_t>(w) * h;
    buf.resize(n * 3 / 2);
    for (int32_t r = 0; r < h; ++r)
        for (int32_t c = 0; c < w; ++c) buf[static_cast<size_t>(r) * w + c] = PatternY(seq, r, c);
    for (int32_t r = 0; r < h / 2; ++r)
        for (int32_t c = 0; c < w; ++c) buf[n + static_cast<size_t>(r) * w + c] = PatternUV(seq, r, c);
    return producer.Write(buf.data(), buf.data() + n, w, w, h, lcvcam::Now100ns(), seq, 1, 0);
}

ProducerThread::ProducerThread(const std::wstring& channel, int32_t w, int32_t h, bool pattern, int64_t seq_base) {
    thread_ = std::thread([this, channel, w, h, pattern, seq_base] {
        FrameWriter fw(channel);
        if (!fw.Open()) return;
        opened_.store(true);
        int64_t seq = 0;
        const int64_t t0 = lcvcam::Now100ns();
        while (!stop_.load()) {
            ++seq;
            if (pattern) fw.WritePattern(w, h, seq_base + seq);
            else fw.WriteUniform(w, h, LumaFor(seq_base + seq), seq_base + seq);
            written_.store(seq);
            const int64_t due = t0 + seq * 333333;
            const int64_t now = lcvcam::Now100ns();
            if (due > now) Sleep(static_cast<DWORD>((due - now) / 10000));
        }
    });
}

ProducerThread::~ProducerThread() { Stop(); }

void ProducerThread::Stop() {
    stop_.store(true);
    if (thread_.joinable()) thread_.join();
}

double Mean(const uint8_t* p, size_t n) {
    uint64_t s = 0;
    for (size_t i = 0; i < n; ++i) s += p[i];
    return n ? static_cast<double>(s) / static_cast<double>(n) : 0.0;
}

double Percentile(std::vector<double> v, double p) {
    if (v.empty()) return 0.0;
    std::sort(v.begin(), v.end());
    const size_t i = std::min(v.size() - 1, static_cast<size_t>(p * static_cast<double>(v.size() - 1) + 0.5));
    return v[i];
}

bool IsElevated() {
    HANDLE token = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return false;
    TOKEN_ELEVATION e{};
    DWORD n = 0;
    const BOOL ok = GetTokenInformation(token, TokenElevation, &e, sizeof(e), &n);
    CloseHandle(token);
    return ok && e.TokenIsElevated;
}

} // namespace vt
