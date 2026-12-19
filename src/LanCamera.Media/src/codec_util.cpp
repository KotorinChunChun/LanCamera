// H.264 codec helpers. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "codec_util.h"
#include <mferror.h>
#include <wrl/implements.h>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <future>

namespace lcm::codec {

using Microsoft::WRL::ClassicCom;
using Microsoft::WRL::Make;
using Microsoft::WRL::RuntimeClass;
using Microsoft::WRL::RuntimeClassFlags;

// ---------------------------------------------------------------------------
// Trace
// ---------------------------------------------------------------------------
bool TraceEnabled() {
    static const bool enabled = [] {
        wchar_t buf[8] = {};
        const DWORD n = GetEnvironmentVariableW(L"LCM_CODEC_TRACE", buf, 8);
        return n > 0 && buf[0] == L'1';
    }();
    return enabled;
}

void Trace(const wchar_t* fmt, ...) {
    if (!TraceEnabled()) return;
    wchar_t buf[1024];
    va_list ap;
    va_start(ap, fmt);
    _vsnwprintf_s(buf, _TRUNCATE, fmt, ap);
    va_end(ap);
    std::fwprintf(stderr, L"[codec] %s\n", buf);
    OutputDebugStringW(buf);
    OutputDebugStringW(L"\n");
}

// ---------------------------------------------------------------------------
// Annex-B
// ---------------------------------------------------------------------------
bool SplitAnnexB(const uint8_t* data, size_t size, std::vector<NalUnit>& out) {
    out.clear();
    if (!data || size < 4) return false;
    // Find start code positions.
    auto find_start = [&](size_t from, size_t& sc_len) -> size_t {
        for (size_t i = from; i + 2 < size; ++i) {
            if (data[i] == 0 && data[i + 1] == 0) {
                if (data[i + 2] == 1) { sc_len = 3; return i; }
                if (i + 3 < size && data[i + 2] == 0 && data[i + 3] == 1) { sc_len = 4; return i; }
            }
        }
        sc_len = 0;
        return size;
    };
    size_t sc = 0;
    size_t pos = find_start(0, sc);
    if (pos != 0) return false; // must begin with a start code
    while (pos < size) {
        const size_t begin = pos + sc;
        size_t next_sc = 0;
        size_t next = find_start(begin, next_sc);
        size_t end = next;
        // Trailing zero bytes belong to the next start code (trailing_zero_8bits).
        while (end > begin && data[end - 1] == 0) --end;
        if (end > begin) {
            NalUnit n;
            n.data = data + begin;
            n.size = end - begin;
            if (n.data[0] & 0x80) return false; // forbidden_zero_bit
            n.type = n.data[0] & 0x1F;
            n.ref_idc = (n.data[0] >> 5) & 3;
            out.push_back(n);
        }
        pos = next;
        sc = next_sc;
    }
    return !out.empty();
}

bool HasNal(const std::vector<NalUnit>& nals, int type) {
    for (auto& n : nals)
        if (n.type == type) return true;
    return false;
}

namespace {

// RBSP bit reader (removes emulation prevention bytes up to a limit).
class BitReader {
public:
    BitReader(const uint8_t* nal, size_t size, size_t limit = 256) {
        // Skip the 1-byte NAL header.
        rbsp_.reserve(size < limit ? size : limit);
        int zeros = 0;
        for (size_t i = 1; i < size && rbsp_.size() < limit; ++i) {
            const uint8_t b = nal[i];
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            rbsp_.push_back(b);
            zeros = (b == 0) ? zeros + 1 : 0;
        }
    }
    bool ok() const { return ok_; }
    uint32_t U(int bits) {
        uint32_t v = 0;
        for (int i = 0; i < bits; ++i) {
            const size_t byte = pos_ >> 3;
            if (byte >= rbsp_.size()) { ok_ = false; return 0; }
            v = (v << 1) | ((rbsp_[byte] >> (7 - (pos_ & 7))) & 1);
            ++pos_;
        }
        return v;
    }
    uint32_t Ue() {
        int lz = 0;
        while (U(1) == 0) {
            if (!ok_ || ++lz > 31) { ok_ = false; return 0; }
        }
        if (lz == 0) return 0;
        return ((1u << lz) - 1) + U(lz);
    }
    int32_t Se() {
        const uint32_t k = Ue();
        return (k & 1) ? static_cast<int32_t>((k + 1) / 2) : -static_cast<int32_t>(k / 2);
    }
private:
    std::vector<uint8_t> rbsp_;
    size_t pos_ = 0;
    bool ok_ = true;
};

void SkipScalingList(BitReader& br, int size) {
    int last = 8, next = 8;
    for (int j = 0; j < size; ++j) {
        if (next != 0) {
            const int delta = br.Se();
            next = (last + delta + 256) % 256;
        }
        last = (next == 0) ? last : next;
    }
}

struct SpsExtra {
    int gaps_allowed = 0;
};

bool ParseSpsFull(const NalUnit& nal, SpsInfo& out, SpsExtra& extra) {
    if (nal.type != kNalSps || nal.size < 4) return false;
    BitReader br(nal.data, nal.size);
    SpsInfo s;
    s.profile_idc = static_cast<int>(br.U(8));
    br.U(8); // constraint flags
    br.U(8); // level
    s.sps_id = static_cast<int>(br.Ue());
    int chroma_format_idc = 1;
    switch (s.profile_idc) {
    case 100: case 110: case 122: case 244: case 44: case 83: case 86: case 118: case 128: case 138: case 139: case 134: case 135: {
        chroma_format_idc = static_cast<int>(br.Ue());
        if (chroma_format_idc == 3) s.separate_colour_plane = static_cast<int>(br.U(1));
        br.Ue(); // bit_depth_luma_minus8
        br.Ue(); // bit_depth_chroma_minus8
        br.U(1); // qpprime_y_zero_transform_bypass
        if (br.U(1)) { // seq_scaling_matrix_present
            const int n = chroma_format_idc != 3 ? 8 : 12;
            for (int i = 0; i < n; ++i)
                if (br.U(1)) SkipScalingList(br, i < 6 ? 16 : 64);
        }
        break;
    }
    default: break;
    }
    s.log2_max_frame_num = static_cast<int>(br.Ue()) + 4;
    const uint32_t poc_type = br.Ue();
    if (poc_type == 0) {
        br.Ue();
    } else if (poc_type == 1) {
        br.U(1);
        br.Se();
        br.Se();
        const uint32_t n = br.Ue();
        if (n > 255) return false;
        for (uint32_t i = 0; i < n; ++i) br.Se();
    }
    br.Ue(); // max_num_ref_frames
    extra.gaps_allowed = static_cast<int>(br.U(1));
    const int w_mbs = static_cast<int>(br.Ue()) + 1;
    const int h_map = static_cast<int>(br.Ue()) + 1;
    const int frame_mbs_only = static_cast<int>(br.U(1));
    if (!frame_mbs_only) br.U(1);
    br.U(1); // direct_8x8_inference
    int cl = 0, cr = 0, ct = 0, cb = 0;
    if (br.U(1)) {
        cl = static_cast<int>(br.Ue());
        cr = static_cast<int>(br.Ue());
        ct = static_cast<int>(br.Ue());
        cb = static_cast<int>(br.Ue());
    }
    if (!br.ok() || s.log2_max_frame_num > 16 || s.sps_id > 31) return false;
    const int crop_x = (chroma_format_idc == 0 || s.separate_colour_plane) ? 1 : 2;
    const int crop_y = ((chroma_format_idc == 1) ? 2 : 1) * (2 - frame_mbs_only);
    s.width = w_mbs * 16 - crop_x * (cl + cr);
    s.height = h_map * 16 * (2 - frame_mbs_only) - crop_y * (ct + cb);
    out = s;
    return true;
}

} // namespace

bool ParseSps(const NalUnit& nal, SpsInfo& out) {
    SpsExtra e;
    return ParseSpsFull(nal, out, e);
}

bool ParsePps(const NalUnit& nal, int& pps_id, int& sps_id) {
    if (nal.type != kNalPps || nal.size < 2) return false;
    BitReader br(nal.data, nal.size, 16);
    pps_id = static_cast<int>(br.Ue());
    sps_id = static_cast<int>(br.Ue());
    return br.ok() && pps_id <= 255 && sps_id <= 31;
}

FrameNumTracker::Verdict FrameNumTracker::Feed(const std::vector<NalUnit>& nals) {
    const NalUnit* slice = nullptr;
    for (auto& n : nals) {
        if (n.type == kNalSps) {
            SpsInfo s;
            SpsExtra e;
            if (ParseSpsFull(n, s, e)) {
                if (e.gaps_allowed) s.log2_max_frame_num = 0; // 0 = do not check gaps
                sps_[s.sps_id] = s;
            }
        } else if (n.type == kNalPps) {
            int p = 0, s = 0;
            if (ParsePps(n, p, s)) pps_to_sps_[p] = s;
        } else if ((n.type == kNalSlice || n.type == kNalIdr) && !slice) {
            slice = &n;
        }
    }
    if (!slice) return Verdict::Ok; // parameter sets / SEI only
    BitReader br(slice->data, slice->size, 32);
    br.Ue(); // first_mb_in_slice
    br.Ue(); // slice_type
    const int pps_id = static_cast<int>(br.Ue());
    auto pit = pps_to_sps_.find(pps_id);
    if (!br.ok() || pit == pps_to_sps_.end()) { have_ref_ = false; return Verdict::Unparsable; }
    auto sit = sps_.find(pit->second);
    if (sit == sps_.end()) { have_ref_ = false; return Verdict::Unparsable; }
    const SpsInfo& sps = sit->second;
    if (sps.separate_colour_plane) br.U(2);
    const int bits = sps.log2_max_frame_num == 0 ? 4 : sps.log2_max_frame_num;
    const int frame_num = static_cast<int>(br.U(bits));
    if (!br.ok()) { have_ref_ = false; return Verdict::Unparsable; }
    if (slice->type == kNalIdr) {
        have_ref_ = true;
        prev_ref_frame_num_ = frame_num;
        return Verdict::Ok;
    }
    if (!have_ref_) return Verdict::NeedsIdr;
    if (sps.log2_max_frame_num != 0) {
        const int max = 1 << sps.log2_max_frame_num;
        const int expected = (prev_ref_frame_num_ + 1) % max;
        if (frame_num != expected) {
            have_ref_ = false;
            return Verdict::Gap;
        }
    }
    if (slice->ref_idc != 0) prev_ref_frame_num_ = frame_num;
    return Verdict::Ok;
}

// ---------------------------------------------------------------------------
// Worker
// ---------------------------------------------------------------------------
void Worker::Start(const wchar_t* name) {
    thread_ = std::thread([this] { Run(); });
    if (name) SetThreadDescription(static_cast<HANDLE>(thread_.native_handle()), name);
}

bool Worker::Post(std::function<void()> fn) {
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (stopping_) return false;
        queue_.push_back(std::move(fn));
    }
    cv_.notify_one();
    return true;
}

HRESULT Worker::Invoke(std::function<HRESULT()> fn) {
    if (IsWorkerThread()) return fn();
    // The promise is broken (-> E_ABORT) if the task is discarded by Stop().
    auto promise = std::make_shared<std::promise<HRESULT>>();
    std::future<HRESULT> fut = promise->get_future();
    const bool posted = Post([promise, fn = std::move(fn)]() mutable { promise->set_value(fn()); });
    if (!posted) return MF_E_SHUTDOWN;
    try {
        return fut.get();
    } catch (...) {
        return E_ABORT;
    }
}

void Worker::Stop(std::function<void()> final_fn) {
    if (!thread_.joinable()) return;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        stopping_ = true;
        final_ = std::move(final_fn);
    }
    cv_.notify_one();
    thread_.join();
}

void Worker::Run() {
    ComThread com;
    for (;;) {
        std::function<void()> fn;
        {
            std::unique_lock<std::mutex> lock(mutex_);
            cv_.wait(lock, [&] { return stopping_ || !queue_.empty(); });
            if (stopping_) break;
            fn = std::move(queue_.front());
            queue_.pop_front();
        }
        fn();
    }
    std::deque<std::function<void()>> rest;
    std::function<void()> final_fn;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        rest.swap(queue_);
        final_fn = std::move(final_);
    }
    rest.clear(); // release captured COM objects inside the apartment
    if (final_fn) final_fn();
}

// ---------------------------------------------------------------------------
// MFT helpers
// ---------------------------------------------------------------------------
std::wstring ActivateName(IMFActivate* activate) {
    wchar_t* name = nullptr;
    UINT32 len = 0;
    std::wstring s;
    if (SUCCEEDED(activate->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &name, &len)) && name) {
        s = name;
        CoTaskMemFree(name);
    }
    return s;
}

HRESULT EnumMfts(const GUID& category, UINT32 flags, const GUID& in_subtype, const GUID& out_subtype,
    std::vector<ComPtr<IMFActivate>>& out) {
    out.clear();
    MFT_REGISTER_TYPE_INFO in{MFMediaType_Video, in_subtype};
    MFT_REGISTER_TYPE_INFO outt{MFMediaType_Video, out_subtype};
    IMFActivate** arr = nullptr;
    UINT32 count = 0;
    const HRESULT hr = MFTEnumEx(category, flags, &in, &outt, &arr, &count);
    if (FAILED(hr)) return hr;
    for (UINT32 i = 0; i < count; ++i) {
        out.emplace_back(arr[i]);
        arr[i]->Release();
    }
    CoTaskMemFree(arr);
    return S_OK;
}

namespace {

// Zero-copy IMFMediaBuffer over an lcm frame (contiguous NV12, pitch = stride).
class FrameBuffer : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IMFMediaBuffer, IMF2DBuffer> {
public:
    explicit FrameBuffer(const Frame* f) {
        lcm_frame_addref(AsHandle(const_cast<Frame*>(f)));
        frame_ = FrameRef(const_cast<Frame*>(f));
        bytes_ = static_cast<DWORD>(f->Bytes());
    }
    // IMFMediaBuffer
    STDMETHODIMP Lock(BYTE** buf, DWORD* max_len, DWORD* cur_len) override {
        if (!buf) return E_POINTER;
        *buf = frame_->memory;
        if (max_len) *max_len = bytes_;
        if (cur_len) *cur_len = bytes_;
        return S_OK;
    }
    STDMETHODIMP Unlock() override { return S_OK; }
    STDMETHODIMP GetCurrentLength(DWORD* len) override { if (!len) return E_POINTER; *len = bytes_; return S_OK; }
    STDMETHODIMP SetCurrentLength(DWORD len) override { return len <= bytes_ ? S_OK : E_INVALIDARG; }
    STDMETHODIMP GetMaxLength(DWORD* len) override { if (!len) return E_POINTER; *len = bytes_; return S_OK; }
    // IMF2DBuffer
    STDMETHODIMP Lock2D(BYTE** scan0, LONG* pitch) override {
        if (!scan0 || !pitch) return E_POINTER;
        *scan0 = frame_->memory;
        *pitch = frame_->stride;
        return S_OK;
    }
    STDMETHODIMP Unlock2D() override { return S_OK; }
    STDMETHODIMP GetScanline0AndPitch(BYTE** scan0, LONG* pitch) override { return Lock2D(scan0, pitch); }
    STDMETHODIMP IsContiguousFormat(BOOL* contiguous) override { if (!contiguous) return E_POINTER; *contiguous = TRUE; return S_OK; }
    STDMETHODIMP GetContiguousLength(DWORD* len) override { return GetMaxLength(len); }
    STDMETHODIMP ContiguousCopyTo(BYTE* dst, DWORD dst_len) override {
        if (!dst) return E_POINTER;
        if (dst_len < bytes_) return E_INVALIDARG;
        std::memcpy(dst, frame_->memory, bytes_);
        return S_OK;
    }
    STDMETHODIMP ContiguousCopyFrom(const BYTE*, DWORD) override { return E_NOTIMPL; } // input frames are immutable
private:
    FrameRef frame_;
    DWORD bytes_ = 0;
};

} // namespace

HRESULT CreateSampleFromFrame(const Frame* frame, LONGLONG time, LONGLONG duration, IMFSample** out) {
    if (!frame || !out) return E_POINTER;
    *out = nullptr;
    ComPtr<FrameBuffer> buf = Make<FrameBuffer>(frame);
    if (!buf) return E_OUTOFMEMORY;
    ComPtr<IMFSample> sample;
    HRESULT hr = MFCreateSample(&sample);
    if (FAILED(hr)) return hr;
    hr = sample->AddBuffer(buf.Get());
    if (FAILED(hr)) return hr;
    sample->SetSampleTime(time);
    sample->SetSampleDuration(duration);
    *out = sample.Detach();
    return S_OK;
}

HRESULT CopySampleBytes(IMFSample* sample, std::vector<uint8_t>& out) {
    out.clear();
    DWORD count = 0;
    HRESULT hr = sample->GetBufferCount(&count);
    if (FAILED(hr)) return hr;
    for (DWORD i = 0; i < count; ++i) {
        ComPtr<IMFMediaBuffer> b;
        hr = sample->GetBufferByIndex(i, &b);
        if (FAILED(hr)) return hr;
        BYTE* p = nullptr;
        DWORD len = 0;
        hr = b->Lock(&p, nullptr, &len);
        if (FAILED(hr)) return hr;
        out.insert(out.end(), p, p + len);
        b->Unlock();
    }
    return S_OK;
}

const wchar_t* HrName(HRESULT hr) {
    switch (hr) {
    case S_OK: return L"S_OK";
    case E_NOTIMPL: return L"E_NOTIMPL";
    case E_INVALIDARG: return L"E_INVALIDARG";
    case MF_E_INVALIDMEDIATYPE: return L"MF_E_INVALIDMEDIATYPE";
    case MF_E_NOTACCEPTING: return L"MF_E_NOTACCEPTING";
    case MF_E_TRANSFORM_NEED_MORE_INPUT: return L"MF_E_TRANSFORM_NEED_MORE_INPUT";
    case MF_E_TRANSFORM_STREAM_CHANGE: return L"MF_E_TRANSFORM_STREAM_CHANGE";
    case MF_E_UNSUPPORTED_D3D_TYPE: return L"MF_E_UNSUPPORTED_D3D_TYPE";
    default: return L"";
    }
}

} // namespace lcm::codec
