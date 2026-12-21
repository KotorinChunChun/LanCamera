// H.264 encoder / decoder tests. Copyright (c) 2026 KotorinChunChun. MIT License.
// The test images are generated here (moving gradient, moving rectangles, static
// checker, optional fresh noise) so that the codec tests do not depend on the
// test pattern generator.
#include "test_framework.h"
#include "lancamera_media.h"
#include <mfapi.h>
#include <mferror.h>
#include <mftransform.h>
#include <psapi.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <condition_variable>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace {

// ---------------------------------------------------------------------------
// Test image
// ---------------------------------------------------------------------------
struct PatternTables {
    int w = 0;
    std::vector<uint8_t> y;     // periodic luma gradient, length w + 880
    std::vector<uint8_t> uv;    // periodic interleaved chroma, length w + 512
    std::vector<uint8_t> check; // 8px checker row (two phases), length 2 * w
};

const PatternTables& Tables(int w) {
    static std::mutex m;
    static std::map<int, PatternTables> cache;
    std::lock_guard<std::mutex> lock(m);
    auto& t = cache[w];
    if (t.w == 0) {
        t.w = w;
        t.y.resize(static_cast<size_t>(w) + 880);
        for (size_t i = 0; i < t.y.size(); ++i) t.y[i] = static_cast<uint8_t>(16 + (i / 4) % 220);
        t.uv.resize(static_cast<size_t>(w) + 512);
        for (size_t i = 0; i < t.uv.size() / 2; ++i) {
            t.uv[2 * i] = static_cast<uint8_t>(64 + (i % 128));
            t.uv[2 * i + 1] = static_cast<uint8_t>(192 - ((i / 2) % 128));
        }
        t.check.resize(static_cast<size_t>(w) * 2);
        for (int x = 0; x < w; ++x) {
            t.check[x] = ((x / 8) & 1) ? 180 : 60;
            t.check[static_cast<size_t>(w) + x] = ((x / 8) & 1) ? 60 : 180;
        }
    }
    return t;
}

// noise_rows: number of rows (from the bottom) filled with fresh noise every frame.
lcm_frame* MakeFrame(int w, int h, int64_t seq, uint32_t flags = LCM_FRAME_FLAG_TEST_PATTERN, int noise_rows = 0) {
    lcm_frame* f = nullptr;
    if (FAILED(lcm_frame_alloc(w, h, &f))) return nullptr;
    lcm_frame_info fi{};
    lcm_frame_get_info(f, &fi);
    const PatternTables& t = Tables(w);
    const int s = static_cast<int>(seq);
    const int rect_w = w / 6, rect_h = h / 4;
    const int rect_x = (s * 12) % (w - rect_w);
    const int rect_y = h / 3;
    const int bar_w = w / 16;
    const int bar_y = (s * 8) % (h - h / 5);
    const int bar_x = w * 3 / 4;
    for (int y = 0; y < h; ++y) {
        uint8_t* row = fi.y + static_cast<size_t>(y) * fi.stride;
        std::memcpy(row, t.y.data() + ((y + 3 * s) % 880), static_cast<size_t>(w));
        if (y >= h * 3 / 4) std::memcpy(row, t.check.data() + (((y / 8) & 1) ? w : 0), static_cast<size_t>(w / 3)); // static checker
        if (y >= rect_y && y < rect_y + rect_h) std::memset(row + rect_x, 235, static_cast<size_t>(rect_w));
        if (y >= bar_y && y < bar_y + h / 5) std::memset(row + bar_x, 40, static_cast<size_t>(bar_w));
    }
    for (int y = 0; y < h / 2; ++y) {
        uint8_t* row = fi.uv + static_cast<size_t>(y) * fi.stride;
        std::memcpy(row, t.uv.data() + 2 * ((y + s) % 256), static_cast<size_t>(w));
    }
    if (noise_rows > 0) {
        uint32_t state = static_cast<uint32_t>(seq * 2654435761u + 12345u);
        for (int y = h - noise_rows; y < h; ++y) {
            uint8_t* row = fi.y + static_cast<size_t>(y) * fi.stride;
            for (int x = 0; x < w; ++x) {
                state ^= state << 13; state ^= state >> 17; state ^= state << 5;
                row[x] = static_cast<uint8_t>(16 + (state % 220));
            }
        }
    }
    lcm_frame_set_meta(f, lcm_clock_now_100ns(), seq, 1, flags);
    return f;
}

double PsnrY(const lcm_frame* a, const lcm_frame* b) {
    lcm_frame_info ia{}, ib{};
    lcm_frame_get_info(a, &ia);
    lcm_frame_get_info(b, &ib);
    if (ia.width != ib.width || ia.height != ib.height) return 0;
    double sse = 0;
    for (int y = 0; y < ia.height; ++y) {
        const uint8_t* pa = ia.y + static_cast<size_t>(y) * ia.stride;
        const uint8_t* pb = ib.y + static_cast<size_t>(y) * ib.stride;
        int64_t row = 0;
        for (int x = 0; x < ia.width; ++x) {
            const int d = pa[x] - pb[x];
            row += d * d;
        }
        sse += static_cast<double>(row);
    }
    const double mse = sse / (static_cast<double>(ia.width) * ia.height);
    if (mse < 1e-10) return 99.0;
    return 10.0 * std::log10(255.0 * 255.0 / mse);
}

// ---------------------------------------------------------------------------
// NAL parsing (independent of the library's parser)
// ---------------------------------------------------------------------------
std::vector<int> NalTypes(const uint8_t* d, size_t n) {
    std::vector<int> types;
    for (size_t i = 0; i + 3 < n; ++i) {
        if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) {
            types.push_back(d[i + 3] & 0x1F);
            i += 2;
        }
    }
    return types;
}
bool Has(const std::vector<int>& v, int t) { return std::find(v.begin(), v.end(), t) != v.end(); }

// ---------------------------------------------------------------------------
// Sinks
// ---------------------------------------------------------------------------
struct Packet {
    std::vector<uint8_t> data;
    int64_t capture = 0, seq = 0, t_out = 0;
    uint32_t flags = 0;
};

struct EncSink {
    std::mutex m;
    std::condition_variable cv;
    std::vector<Packet> packets;
    std::atomic<bool> closed{false};
    std::atomic<int> after_close{0};
    std::atomic<int64_t> max_seq{-1}; // highest sequence delivered so far
    size_t Count() { std::lock_guard<std::mutex> l(m); return packets.size(); }
    bool WaitCount(size_t n, int timeout_ms) {
        std::unique_lock<std::mutex> l(m);
        return cv.wait_for(l, std::chrono::milliseconds(timeout_ms), [&] { return packets.size() >= n; });
    }
};

void LCM_CALL OnPacket(void* user, const uint8_t* data, int32_t size, int64_t capture, int64_t seq, uint32_t flags) {
    auto* s = static_cast<EncSink*>(user);
    if (s->closed.load()) s->after_close.fetch_add(1);
    for (int64_t cur = s->max_seq.load(); seq > cur && !s->max_seq.compare_exchange_weak(cur, seq);) {}
    Packet p;
    p.data.assign(data, data + size);
    p.capture = capture;
    p.seq = seq;
    p.flags = flags;
    p.t_out = lcm_clock_now_100ns();
    {
        std::lock_guard<std::mutex> l(s->m);
        s->packets.push_back(std::move(p));
    }
    s->cv.notify_all();
}

struct Decoded {
    lcm_frame* frame = nullptr;
    int64_t seq = 0, t_out = 0;
};

struct DecSink {
    std::mutex m;
    std::condition_variable cv;
    std::vector<Decoded> frames;
    bool keep = true;
    std::atomic<bool> closed{false};
    std::atomic<int> after_close{0};
    ~DecSink() { Clear(); }
    void Clear() {
        std::lock_guard<std::mutex> l(m);
        for (auto& d : frames) if (d.frame) lcm_frame_release(d.frame);
        frames.clear();
    }
    size_t Count() { std::lock_guard<std::mutex> l(m); return frames.size(); }
    bool WaitCount(size_t n, int timeout_ms) {
        std::unique_lock<std::mutex> l(m);
        return cv.wait_for(l, std::chrono::milliseconds(timeout_ms), [&] { return frames.size() >= n; });
    }
};

void LCM_CALL OnFrame(void* user, lcm_frame* frame) {
    auto* s = static_cast<DecSink*>(user);
    if (s->closed.load()) s->after_close.fetch_add(1);
    lcm_frame_info fi{};
    lcm_frame_get_info(frame, &fi);
    Decoded d;
    d.seq = fi.sequence;
    d.t_out = lcm_clock_now_100ns();
    if (s->keep) {
        lcm_frame_addref(frame);
        d.frame = frame;
    }
    {
        std::lock_guard<std::mutex> l(s->m);
        s->frames.push_back(d);
    }
    s->cv.notify_all();
}

// ---------------------------------------------------------------------------
// Utilities
// ---------------------------------------------------------------------------
class Pacer {
public:
    explicit Pacer(double fps) : period_(static_cast<int64_t>(1e7 / fps)) {
        timer_ = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        t0_ = lcm_clock_now_100ns();
    }
    ~Pacer() { if (timer_) CloseHandle(timer_); }
    void Wait() {
        const int64_t target = t0_ + period_ * i_++;
        const int64_t now = lcm_clock_now_100ns();
        if (target > now && timer_) {
            LARGE_INTEGER due;
            due.QuadPart = -(target - now);
            SetWaitableTimer(timer_, &due, 0, nullptr, nullptr, FALSE);
            WaitForSingleObject(timer_, 1000);
        }
        // How late this tick is (> 1 period: the caller will submit back to back).
        late_max_ms_ = std::max(late_max_ms_, (lcm_clock_now_100ns() - target) / 1e4);
    }
    double LateMaxMs() const { return late_max_ms_; }
private:
    double late_max_ms_ = 0;
    HANDLE timer_ = nullptr;
    int64_t period_;
    int64_t t0_ = 0;
    int64_t i_ = 0;
};

struct Stats { double median = 0, p95 = 0, max = 0, mean = 0; size_t n = 0; };
Stats MakeStats(std::vector<double> v) {
    Stats s;
    if (v.empty()) return s;
    std::sort(v.begin(), v.end());
    s.n = v.size();
    s.median = v[v.size() / 2];
    s.p95 = v[std::min(v.size() - 1, static_cast<size_t>(std::ceil(v.size() * 0.95)) - 1)];
    s.max = v.back();
    double sum = 0;
    for (double x : v) sum += x;
    s.mean = sum / v.size();
    return s;
}

double CpuMs() {
    FILETIME c, e, k, u;
    GetProcessTimes(GetCurrentProcess(), &c, &e, &k, &u);
    auto to = [](FILETIME f) { return (static_cast<uint64_t>(f.dwHighDateTime) << 32 | f.dwLowDateTime) / 10000.0; };
    return to(k) + to(u);
}

// System-wide CPU times (all logical processors).
struct CpuTimes { uint64_t idle = 0, total = 0; };
CpuTimes SystemCpuTimes() {
    FILETIME i, k, u;
    GetSystemTimes(&i, &k, &u);
    auto v = [](FILETIME f) { return static_cast<uint64_t>(f.dwHighDateTime) << 32 | f.dwLowDateTime; };
    return {v(i), v(k) + v(u)}; // kernel time includes idle time
}
// Fraction of CPU time the whole system was idle since `from`.
double IdleFractionSince(const CpuTimes& from) {
    const CpuTimes now = SystemCpuTimes();
    const uint64_t total = now.total - from.total;
    return total ? static_cast<double>(now.idle - from.idle) / static_cast<double>(total) : 1.0;
}

bool HaveHwEncoder() {
    MFT_REGISTER_TYPE_INFO in{MFMediaType_Video, MFVideoFormat_NV12}, out{MFMediaType_Video, MFVideoFormat_H264};
    IMFActivate** arr = nullptr;
    UINT32 n = 0;
    if (FAILED(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER, &in, &out, &arr, &n))) return false;
    for (UINT32 i = 0; i < n; ++i) arr[i]->Release();
    CoTaskMemFree(arr);
    return n > 0;
}

std::string Narrow(const wchar_t* w) {
    char buf[256];
    WideCharToMultiByte(CP_UTF8, 0, w, -1, buf, sizeof(buf), nullptr, nullptr);
    return buf;
}

lcm_encoder_config EncCfg(int w, int h, int kbps, uint32_t flags, int gop = 0) {
    lcm_encoder_config c{};
    c.width = w;
    c.height = h;
    c.fps_num = 30;
    c.fps_den = 1;
    c.bitrate_kbps = kbps;
    c.gop_frames = gop;
    c.flags = flags;
    return c;
}

// Tells the encoder's latency bound apart from real frame loss in paced tests.
// By design (dev/v0.0.1-imp.md: late uncompressed frames are thinned) the encoder
// keeps at most 2 frames waiting for the MFT (kMaxPending in encoder.cpp) and drops
// the oldest when a third is submitted. So frame d can only be dropped that way if
// it was still waiting when frame d+2 was submitted: no packet with sequence >= d
// had been delivered by then (the queue is FIFO). This happens when the encoder
// thread is starved (CPU/GPU contention) and is correct behaviour. Any other
// missing frame (e.g. the last two, or one the encoder was not behind for) is a
// real loss.
struct DropCheck {
    std::vector<int64_t> delivered_before; // index = submitted sequence
    void BeforeSubmit(const EncSink& s) { delivered_before.push_back(s.max_seq.load()); }
    struct Result { int latency_drops = 0, unexplained = 0; };
    Result Analyse(const char* tag, const std::vector<Packet>& packets) const {
        const int count = static_cast<int>(delivered_before.size());
        std::vector<bool> seen(static_cast<size_t>(count), false);
        for (auto& p : packets) if (p.seq >= 0 && p.seq < count) seen[static_cast<size_t>(p.seq)] = true;
        Result r;
        std::string dropped, lost;
        for (int d = 0; d < count; ++d) {
            if (seen[static_cast<size_t>(d)]) continue;
            const bool behind = d + 2 < count && delivered_before[static_cast<size_t>(d) + 2] < d;
            if (behind) { ++r.latency_drops; dropped += " " + std::to_string(d); }
            else { ++r.unexplained; lost += " " + std::to_string(d); }
        }
        if (!dropped.empty()) std::printf("    NOTE %s: encoder >= 2 frames behind, dropped by its latency bound:%s\n", tag, dropped.c_str());
        if (!lost.empty()) std::printf("    %s: missing without encoder backlog:%s\n", tag, lost.c_str());
        return r;
    }
};

// Encodes `frames` frames serially (waits for each packet before the next frame).
// Returns false on timeout.
bool EncodeSerial(lcm_encoder* enc, EncSink& sink, int w, int h, int first, int count, int force_at = -1, int noise_rows = 0) {
    for (int i = first; i < first + count; ++i) {
        lcm_frame* f = MakeFrame(w, h, i, LCM_FRAME_FLAG_TEST_PATTERN, noise_rows);
        const size_t before = sink.Count();
        const HRESULT hr = lcm_encoder_encode(enc, f, i == force_at ? 1 : 0);
        lcm_frame_release(f);
        if (FAILED(hr)) return false;
        if (!sink.WaitCount(before + 1, 2000)) return false;
    }
    return true;
}

// ---------------------------------------------------------------------------
// Round trip measurement
// ---------------------------------------------------------------------------
struct RoundTrip {
    std::string enc_name, dec_name;
    int enc_hw = 0, dec_hw = 0;
    Stats psnr, enc_lat_ms, dec_lat_ms;
    double psnr_min = 0;
    int enc_backlog_max = 0, dec_backlog_max = 0;
    size_t packets = 0, decoded = 0;
    DropCheck::Result drops;
    double pacer_late_max_ms = 0;
    size_t dec_accepted = 0;
    int dec_refused = 0, dec_refused_unexplained = 0;
    double kbps = 0;
    double enc_cpu_ms_per_frame = 0, dec_cpu_ms_per_frame = 0;
    bool ok = false;
    std::string error;
};

RoundTrip RunRoundTrip(int w, int h, int kbps, uint32_t enc_flags, uint32_t dec_flags, int frames) {
    RoundTrip r;
    EncSink es;
    lcm_encoder* enc = nullptr;
    lcm_encoder_config cfg = EncCfg(w, h, kbps, enc_flags);
    if (FAILED(lcm_encoder_create(&cfg, OnPacket, &es, &enc))) { r.error = "encoder_create"; return r; }
    lcm_codec_info ei{};
    lcm_encoder_get_info(enc, &ei);
    r.enc_name = Narrow(ei.name);
    r.enc_hw = ei.is_hardware;

    // Stage 1: encode, paced at 30 fps.
    std::map<int64_t, int64_t> t_in;
    DropCheck drop;
    {
        Pacer pacer(30.0);
        const double cpu0 = CpuMs();
        for (int i = 0; i < frames; ++i) {
            lcm_frame* f = MakeFrame(w, h, i);
            pacer.Wait();
            const int backlog = i - static_cast<int>(es.Count());
            r.enc_backlog_max = std::max(r.enc_backlog_max, backlog);
            lcm_frame_set_meta(f, lcm_clock_now_100ns(), i, 1, LCM_FRAME_FLAG_TEST_PATTERN);
            t_in[i] = lcm_clock_now_100ns();
            drop.BeforeSubmit(es);
            const HRESULT hr = lcm_encoder_encode(enc, f, 0);
            lcm_frame_release(f);
            if (FAILED(hr)) { r.error = "encode"; break; }
        }
        // Drain: frames still inside the encoder are delivered (a dropped frame never
        // arrives, so this then waits the full timeout).
        es.WaitCount(static_cast<size_t>(frames), 3000);
        r.pacer_late_max_ms = pacer.LateMaxMs();
        r.enc_cpu_ms_per_frame = (CpuMs() - cpu0) / frames; // includes pattern generation
    }
    lcm_encoder_close(enc);
    std::vector<Packet> packets;
    {
        std::lock_guard<std::mutex> l(es.m);
        packets = es.packets;
    }
    r.packets = packets.size();
    r.drops = drop.Analyse("encoder", packets);
    std::vector<double> el;
    size_t bytes = 0;
    for (auto& p : packets) {
        el.push_back((p.t_out - t_in[p.seq]) / 1e4);
        bytes += p.data.size();
    }
    r.enc_lat_ms = MakeStats(el);
    r.kbps = bytes * 8.0 / (frames / 30.0) / 1000.0;
    if (packets.empty()) { r.error = "no packets"; return r; }

    // Stage 2: decode, paced at 30 fps.
    DecSink ds;
    lcm_decoder* dec = nullptr;
    if (FAILED(lcm_decoder_create(dec_flags, 77, OnFrame, &ds, &dec))) { r.error = "decoder_create"; return r; }
    lcm_codec_info di{};
    lcm_decoder_get_info(dec, &di);
    r.dec_name = Narrow(di.name);
    r.dec_hw = di.is_hardware;
    std::map<int64_t, int64_t> d_in;
    {
        // By design the decoder refuses input (S_FALSE) when 16 access units are
        // already waiting for its worker and then waits for the next IDR. A refusal
        // run must therefore start while >= 16 accepted AUs are not decoded yet.
        Pacer pacer(30.0);
        const double cpu0 = CpuMs();
        bool refusing = false;
        for (size_t i = 0; i < packets.size(); ++i) {
            pacer.Wait();
            const size_t out_before = ds.Count();
            r.dec_backlog_max = std::max(r.dec_backlog_max, static_cast<int>(i) - static_cast<int>(out_before));
            d_in[packets[i].seq] = lcm_clock_now_100ns();
            const HRESULT hr = lcm_decoder_decode(dec, packets[i].data.data(), static_cast<int32_t>(packets[i].data.size()), packets[i].capture, packets[i].seq);
            if (hr == S_OK) { ++r.dec_accepted; refusing = false; continue; }
            if (hr != S_FALSE) { r.error = "decode"; break; }
            ++r.dec_refused;
            const bool key = (packets[i].flags & LCM_PACKET_FLAG_KEYFRAME) != 0;
            if ((!refusing || key) && r.dec_accepted - out_before < 16) ++r.dec_refused_unexplained;
            refusing = true;
        }
        ds.WaitCount(r.dec_accepted, 3000);
        r.dec_cpu_ms_per_frame = (CpuMs() - cpu0) / packets.size();
    }
    lcm_decoder_close(dec);
    r.decoded = ds.frames.size();
    std::vector<double> dl, ps;
    r.psnr_min = 99;
    for (auto& d : ds.frames) {
        dl.push_back((d.t_out - d_in[d.seq]) / 1e4);
        lcm_frame* src = MakeFrame(w, h, d.seq);
        const double p = PsnrY(src, d.frame);
        lcm_frame_release(src);
        ps.push_back(p);
        r.psnr_min = std::min(r.psnr_min, p);
    }
    r.dec_lat_ms = MakeStats(dl);
    r.psnr = MakeStats(ps);
    r.ok = r.error.empty();
    return r;
}

void PrintRoundTrip(const char* tag, const RoundTrip& r) {
    std::printf("    %s: enc=%s(%s) dec=%s(%s) packets=%zu decoded=%zu\n", tag, r.enc_name.c_str(), r.enc_hw ? "HW" : "SW",
        r.dec_name.c_str(), r.dec_hw ? "HW" : "SW", r.packets, r.decoded);
    char n[128];
    snprintf(n, sizeof(n), "%s.psnr_y_avg", tag); LCM_METRIC(n, r.psnr.mean, "dB");
    snprintf(n, sizeof(n), "%s.psnr_y_min", tag); LCM_METRIC(n, r.psnr_min, "dB");
    snprintf(n, sizeof(n), "%s.bitrate", tag); LCM_METRIC(n, r.kbps, "kbps");
    snprintf(n, sizeof(n), "%s.enc_latency_median", tag); LCM_METRIC(n, r.enc_lat_ms.median, "ms");
    snprintf(n, sizeof(n), "%s.enc_latency_p95", tag); LCM_METRIC(n, r.enc_lat_ms.p95, "ms");
    snprintf(n, sizeof(n), "%s.enc_latency_max", tag); LCM_METRIC(n, r.enc_lat_ms.max, "ms");
    snprintf(n, sizeof(n), "%s.dec_latency_median", tag); LCM_METRIC(n, r.dec_lat_ms.median, "ms");
    snprintf(n, sizeof(n), "%s.dec_latency_p95", tag); LCM_METRIC(n, r.dec_lat_ms.p95, "ms");
    snprintf(n, sizeof(n), "%s.dec_latency_max", tag); LCM_METRIC(n, r.dec_lat_ms.max, "ms");
    snprintf(n, sizeof(n), "%s.enc_backlog_max", tag); LCM_METRIC(n, r.enc_backlog_max, "frames");
    snprintf(n, sizeof(n), "%s.dec_backlog_max", tag); LCM_METRIC(n, r.dec_backlog_max, "frames");
    snprintf(n, sizeof(n), "%s.enc_cpu_per_frame", tag); LCM_METRIC(n, r.enc_cpu_ms_per_frame, "ms");
    snprintf(n, sizeof(n), "%s.dec_cpu_per_frame", tag); LCM_METRIC(n, r.dec_cpu_ms_per_frame, "ms");
}

} // namespace

// ---------------------------------------------------------------------------
// Tests
// ---------------------------------------------------------------------------
LCM_TEST("codec.list_mfts") {
    struct Q { const GUID* cat; UINT32 flags; GUID in, out; const char* label; };
    const Q qs[] = {
        {&MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER, MFVideoFormat_NV12, MFVideoFormat_H264, "encoder HW"},
        {&MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER, MFVideoFormat_NV12, MFVideoFormat_H264, "encoder SW"},
        {&MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER, MFVideoFormat_H264, MFVideoFormat_NV12, "decoder HW"},
        {&MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER, MFVideoFormat_H264, MFVideoFormat_NV12, "decoder SW"},
    };
    int total = 0;
    for (auto& q : qs) {
        MFT_REGISTER_TYPE_INFO in{MFMediaType_Video, q.in}, out{MFMediaType_Video, q.out};
        IMFActivate** arr = nullptr;
        UINT32 n = 0;
        LCM_CHECK_HR(MFTEnumEx(*q.cat, q.flags, &in, &out, &arr, &n));
        for (UINT32 i = 0; i < n; ++i) {
            wchar_t* name = nullptr;
            UINT32 len = 0;
            arr[i]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &name, &len);
            std::printf("    %s: %s\n", q.label, name ? Narrow(name).c_str() : "?");
            CoTaskMemFree(name);
            arr[i]->Release();
        }
        CoTaskMemFree(arr);
        total += static_cast<int>(n);
    }
    LCM_CHECK(total > 0);
}

// Creation time matters for connection speed (encoder is created when a peer connects).
LCM_TEST("codec.create_time") {
    struct Case { const char* name; bool enc; uint32_t flags; };
    const Case cases[] = {
        {"enc_hw", true, LCM_ENC_FLAG_REQUIRE_HW}, {"enc_sw", true, LCM_ENC_FLAG_FORCE_SW},
        {"dec_hw", false, LCM_DEC_FLAG_PREFER_HW}, {"dec_sw", false, LCM_DEC_FLAG_FORCE_SW},
    };
    for (auto& c : cases) {
        if (c.enc && (c.flags & LCM_ENC_FLAG_REQUIRE_HW) && !HaveHwEncoder()) continue;
        std::vector<double> create_ms, close_ms;
        for (int i = 0; i < 6; ++i) {
            EncSink es;
            DecSink ds;
            const int64_t t0 = lcm_clock_now_100ns();
            lcm_encoder* enc = nullptr;
            lcm_decoder* dec = nullptr;
            if (c.enc) {
                lcm_encoder_config cfg = EncCfg(1920, 1080, 4000, c.flags);
                LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
            } else {
                LCM_CHECK_HR(lcm_decoder_create(c.flags, 1, OnFrame, &ds, &dec));
            }
            const int64_t t1 = lcm_clock_now_100ns();
            if (enc) lcm_encoder_close(enc);
            if (dec) lcm_decoder_close(dec);
            const int64_t t2 = lcm_clock_now_100ns();
            create_ms.push_back((t1 - t0) / 1e4);
            close_ms.push_back((t2 - t1) / 1e4);
        }
        char m[96];
        snprintf(m, sizeof(m), "create.%s_first_ms", c.name); LCM_METRIC(m, create_ms[0], "ms");
        create_ms.erase(create_ms.begin());
        Stats s = MakeStats(create_ms);
        snprintf(m, sizeof(m), "create.%s_median_ms", c.name); LCM_METRIC(m, s.median, "ms");
        snprintf(m, sizeof(m), "create.%s_max_ms", c.name); LCM_METRIC(m, s.max, "ms");
        snprintf(m, sizeof(m), "create.%s_close_median_ms", c.name); LCM_METRIC(m, MakeStats(close_ms).median, "ms");
    }
}

// After the first hardware encoder, a spare MFT instance is pre-activated (500 ms
// later, below-normal priority) so the next
// create only configures it. Every stream must still start fresh (IDR with SPS/PPS,
// full quality) at its own configuration.
LCM_TEST("codec.encoder_spare_create") {
    if (!HaveHwEncoder()) return;
    struct Sz { int w, h; };
    const Sz sizes[] = {{1920, 1080}, {1280, 720}, {640, 360}, {1920, 1080}};
    std::vector<double> create_ms, idle;
    for (int round = 0; round < 8; ++round) {
        const Sz& z = sizes[round % 4];
        if (round > 0) {
            const CpuTimes idle0 = SystemCpuTimes();
            Sleep(900); // a reconnect, not a back-to-back create (spare starts 500 ms after create)
            idle.push_back(IdleFractionSince(idle0));
        }
        EncSink es;
        lcm_encoder* enc = nullptr;
        lcm_encoder_config cfg = EncCfg(z.w, z.h, 3000 + 500 * round, LCM_ENC_FLAG_REQUIRE_HW);
        const int64_t t0 = lcm_clock_now_100ns();
        LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
        create_ms.push_back((lcm_clock_now_100ns() - t0) / 1e4);
        LCM_CHECK(EncodeSerial(enc, es, z.w, z.h, 0, 5));
        lcm_encoder_close(enc);
        LCM_CHECK(es.packets.size() == 5);
        const auto t = NalTypes(es.packets[0].data.data(), es.packets[0].data.size());
        LCM_CHECK_MSG((es.packets[0].flags & LCM_PACKET_FLAG_KEYFRAME) && Has(t, 7) && Has(t, 8) && Has(t, 5), "round %d: first packet is not IDR+SPS/PPS", round);
        for (size_t i = 1; i < 5; ++i) LCM_CHECK(!(es.packets[i].flags & LCM_PACKET_FLAG_KEYFRAME));
        DecSink ds;
        lcm_decoder* dec = nullptr;
        LCM_CHECK_HR(lcm_decoder_create(LCM_DEC_FLAG_FORCE_SW, 1, OnFrame, &ds, &dec));
        for (size_t i = 0; i < 5; ++i) {
            LCM_CHECK(lcm_decoder_decode(dec, es.packets[i].data.data(), static_cast<int32_t>(es.packets[i].data.size()), 0, es.packets[i].seq) == S_OK);
            LCM_CHECK(ds.WaitCount(i + 1, 2000));
        }
        lcm_decoder_close(dec);
        std::printf("    round %d %dx%d psnr:", round, z.w, z.h);
        for (auto& d : ds.frames) {
            lcm_frame* sf = MakeFrame(z.w, z.h, d.seq);
            std::printf(" %.1f", PsnrY(sf, d.frame));
            lcm_frame_release(sf);
        }
        std::printf(" (%zu bytes IDR)\n", es.packets[0].data.size());
        lcm_frame_info fi{};
        lcm_frame_get_info(ds.frames.back().frame, &fi);
        lcm_frame* src = MakeFrame(z.w, z.h, 4);
        const double p = PsnrY(src, ds.frames.back().frame);
        lcm_frame_release(src);
        LCM_CHECK_MSG(fi.width == z.w && fi.height == z.h && p > 50.0, "round %d: %dx%d psnr %.1f (fresh-state quality expected)", round, fi.width, fi.height, p);
    }
    std::vector<double> later(create_ms.begin() + 1, create_ms.end());
    LCM_METRIC("spare.enc_hw_create_first_ms", create_ms[0], "ms");
    LCM_METRIC("spare.enc_hw_create_median_ms", MakeStats(later).median, "ms");
    LCM_METRIC("spare.enc_hw_create_max_ms", MakeStats(later).max, "ms");
    // Timing budget, checked only on a mostly idle PC: the spare is built at
    // below-normal priority by design (it must not slow down the stream that is
    // starting), so under CPU contention it may not be ready in time, and the
    // configure step itself stretches (measured 55-67 ms with a CPU burner while the
    // spare was still used; a create without spare takes 120-200 ms).
    std::vector<double> timed;
    for (size_t i = 0; i < later.size(); ++i) if (idle[i] >= 0.5) timed.push_back(later[i]);
    LCM_METRIC("spare.system_idle_median", MakeStats(idle).median * 100.0, "%");
    LCM_METRIC("spare.timed_rounds", timed.size(), "rounds");
    if (timed.size() < 3) {
        std::printf("    SKIP spare timing check: CPU busy (< 50 %% idle) in %zu of %zu waits\n", later.size() - timed.size(), later.size());
        return;
    }
    LCM_CHECK_MSG(MakeStats(timed).median < 60.0, "creating a hardware encoder with a spare took %.1f ms", MakeStats(timed).median);
}

LCM_TEST("codec.encoder_create_keeps_no_handles") {
    // Regression: IMFActivate::ActivateObject on the hardware MFT kept 3 handles per
    // instance for the process lifetime (497 / 844 handles in the 24 h run).
    if (!HaveHwEncoder()) { std::printf("    NOTE: no hardware H.264 encoder, skipped\n"); return; }
    lcm_frame* f = MakeFrame(1280, 720, 0);
    const int warmup = 4, rounds = 16;
    DWORD h0 = 0, h1 = 0;
    for (int i = 0; i < warmup + rounds; ++i) {
        if (i == warmup) {
            Sleep(1500); // the detached spare builder has finished
            GetProcessHandleCount(GetCurrentProcess(), &h0);
        }
        EncSink es;
        lcm_encoder* enc = nullptr;
        lcm_encoder_config cfg = EncCfg(1280, 720, 4000, LCM_ENC_FLAG_REQUIRE_HW);
        LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
        LCM_CHECK_HR(lcm_encoder_encode(enc, f, 0));
        Sleep((i & 1) ? 700 : 30); // odd rounds leave time for a spare, even ones do not
        lcm_encoder_close(enc);
        es.closed = true;
    }
    Sleep(1500);
    GetProcessHandleCount(GetCurrentProcess(), &h1);
    lcm_frame_release(f);
    const int growth = static_cast<int>(h1) - static_cast<int>(h0);
    LCM_METRIC("encoder_create.handle_growth", static_cast<double>(growth), "handles");
    LCM_CHECK_MSG(growth < rounds, "handles grew from %lu to %lu over %d hardware encoders", h0, h1, rounds);
}

LCM_TEST("codec.encoder_rejects_bad_config") {
    lcm_encoder* enc = nullptr;
    lcm_encoder_config c = EncCfg(1919, 1080, 4000, LCM_ENC_FLAG_FORCE_SW);
    LCM_CHECK(FAILED(lcm_encoder_create(&c, OnPacket, nullptr, &enc)) && !enc);
    c = EncCfg(1920, 1080, 0, LCM_ENC_FLAG_FORCE_SW);
    LCM_CHECK(FAILED(lcm_encoder_create(&c, OnPacket, nullptr, &enc)));
    c = EncCfg(1920, 1080, 4000, LCM_ENC_FLAG_FORCE_SW | LCM_ENC_FLAG_REQUIRE_HW);
    LCM_CHECK(FAILED(lcm_encoder_create(&c, OnPacket, nullptr, &enc)));
    // Wrong frame size.
    EncSink es;
    c = EncCfg(1280, 720, 4000, LCM_ENC_FLAG_FORCE_SW);
    LCM_CHECK_HR(lcm_encoder_create(&c, OnPacket, &es, &enc));
    lcm_frame* f = MakeFrame(1920, 1080, 0);
    LCM_CHECK(lcm_encoder_encode(enc, f, 0) == E_INVALIDARG);
    lcm_frame_release(f);
    lcm_encoder_close(enc);
    // Decoder: garbage input.
    DecSink ds;
    lcm_decoder* dec = nullptr;
    LCM_CHECK_HR(lcm_decoder_create(LCM_DEC_FLAG_FORCE_SW, 1, OnFrame, &ds, &dec));
    const uint8_t junk[] = {1, 2, 3, 4, 5, 6, 7, 8};
    LCM_CHECK(lcm_decoder_decode(dec, junk, sizeof(junk), 0, 0) == S_FALSE);
    LCM_CHECK(lcm_decoder_needs_keyframe(dec) == 1);
    lcm_decoder_close(dec);
}

static void RoundTripCase(const char* tag, int w, int h, int kbps, bool hw, int frames, double min_avg, double min_min) {
    if (hw && !HaveHwEncoder()) { std::printf("    NOTE: no hardware H.264 encoder, skipped\n"); return; }
    const uint32_t ef = hw ? LCM_ENC_FLAG_REQUIRE_HW : LCM_ENC_FLAG_FORCE_SW;
    const uint32_t df = hw ? LCM_DEC_FLAG_PREFER_HW : LCM_DEC_FLAG_FORCE_SW;
    RoundTrip r = RunRoundTrip(w, h, kbps, ef, df, frames);
    PrintRoundTrip(tag, r);
    LCM_CHECK_MSG(r.ok, "error: %s", r.error.c_str());
    LCM_CHECK(r.enc_hw == (hw ? 1 : 0));
    char m[96];
    snprintf(m, sizeof(m), "%s.enc_latency_drops", tag); LCM_METRIC(m, r.drops.latency_drops, "frames");
    snprintf(m, sizeof(m), "%s.pacer_late_max", tag); LCM_METRIC(m, r.pacer_late_max_ms, "ms");
    // Every frame must be encoded unless the encoder's latency bound dropped it
    // (see DropCheck); a starved run must still have encoded most of the stream.
    LCM_CHECK_MSG(r.drops.unexplained == 0, "%d frames lost (packets %zu of %d)", r.drops.unexplained, r.packets, frames);
    LCM_CHECK_MSG(r.packets >= static_cast<size_t>(frames / 2), "packets %zu of %d", r.packets, frames);
    snprintf(m, sizeof(m), "%s.dec_refused_backlog", tag); LCM_METRIC(m, r.dec_refused, "packets");
    if (r.dec_refused > 0) std::printf("    NOTE %s: decoder >= 16 access units behind, refused %d until the next IDR\n", tag, r.dec_refused);
    LCM_CHECK_MSG(r.dec_refused_unexplained == 0, "%d packets refused without decoder backlog", r.dec_refused_unexplained);
    LCM_CHECK_MSG(r.decoded == r.dec_accepted, "decoded %zu of %zu accepted (%zu packets)", r.decoded, r.dec_accepted, r.packets);
    LCM_CHECK_MSG(r.psnr.mean >= min_avg && r.psnr_min >= min_min, "psnr avg %.2f min %.2f", r.psnr.mean, r.psnr_min);
}

LCM_TEST("codec.roundtrip_1080p_hw") { RoundTripCase("rt1080_hw", 1920, 1080, 4000, true, 120, 34.0, 28.0); }
LCM_TEST("codec.roundtrip_1080p_sw") { RoundTripCase("rt1080_sw", 1920, 1080, 4000, false, 120, 34.0, 28.0); }
LCM_TEST("codec.roundtrip_720p_hw") { RoundTripCase("rt720_hw", 1280, 720, 4000, true, 90, 36.0, 30.0); }
LCM_TEST("codec.roundtrip_720p_sw") { RoundTripCase("rt720_sw", 1280, 720, 4000, false, 90, 36.0, 30.0); }
LCM_TEST("codec.roundtrip_4k_hw") { RoundTripCase("rt4k_hw", 3840, 2160, 8000, true, 60, 32.0, 26.0); }
LCM_TEST("codec.roundtrip_4k_sw[slow]") { RoundTripCase("rt4k_sw", 3840, 2160, 8000, false, 60, 32.0, 26.0); }

// Latency: each frame is fed only after the previous output arrived, so an encoder
// or decoder that needs frame N+1 to emit frame N would time out here.
static void SerialLatencyCase(const char* tag, bool hw) {
    if (hw && !HaveHwEncoder()) { std::printf("    NOTE: no hardware H.264 encoder, skipped\n"); return; }
    const int w = 1920, h = 1080, n = 150;
    EncSink es;
    lcm_encoder* enc = nullptr;
    lcm_encoder_config cfg = EncCfg(w, h, 4000, hw ? LCM_ENC_FLAG_REQUIRE_HW : LCM_ENC_FLAG_FORCE_SW);
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
    std::vector<lcm_frame*> src;
    for (int i = 0; i < n; ++i) src.push_back(MakeFrame(w, h, i));
    std::vector<double> lat;
    const double cpu0 = CpuMs();
    const int64_t wall0 = lcm_clock_now_100ns();
    bool timeout = false;
    for (int i = 0; i < n && !timeout; ++i) {
        const int64_t t0 = lcm_clock_now_100ns();
        LCM_CHECK_HR(lcm_encoder_encode(enc, src[i], 0));
        if (!es.WaitCount(static_cast<size_t>(i) + 1, 1000)) timeout = true;
        else lat.push_back((es.packets.back().t_out - t0) / 1e4);
    }
    const double enc_wall_ms = (lcm_clock_now_100ns() - wall0) / 1e4;
    const double enc_cpu = CpuMs() - cpu0;
    lcm_encoder_close(enc);
    for (auto* f : src) lcm_frame_release(f);
    LCM_CHECK_MSG(!timeout, "encoder did not emit frame %zu before the next input (output delay > 0 frames)", lat.size());
    Stats es_ = MakeStats(lat);
    char m[128];
    snprintf(m, sizeof(m), "%s.enc_frame_ms_median", tag); LCM_METRIC(m, es_.median, "ms");
    snprintf(m, sizeof(m), "%s.enc_frame_ms_p95", tag); LCM_METRIC(m, es_.p95, "ms");
    snprintf(m, sizeof(m), "%s.enc_frame_ms_max", tag); LCM_METRIC(m, es_.max, "ms");
    snprintf(m, sizeof(m), "%s.enc_cpu_percent_of_core_at_30fps", tag); LCM_METRIC(m, enc_cpu / n / 33.333 * 100.0, "%");
    snprintf(m, sizeof(m), "%s.enc_cpu_ms_per_frame", tag); LCM_METRIC(m, enc_cpu / n, "ms");
    (void)enc_wall_ms;

    // Decoders: HW (DXVA) and SW on the same stream.
    for (int d = 0; d < 2; ++d) {
        DecSink ds;
        ds.keep = false;
        lcm_decoder* dec = nullptr;
        LCM_CHECK_HR(lcm_decoder_create(d == 0 ? LCM_DEC_FLAG_PREFER_HW : LCM_DEC_FLAG_FORCE_SW, 1, OnFrame, &ds, &dec));
        lcm_codec_info di{};
        lcm_decoder_get_info(dec, &di);
        std::vector<double> dl;
        const double c0 = CpuMs();
        bool dto = false;
        for (size_t i = 0; i < es.packets.size() && !dto; ++i) {
            const int64_t t0 = lcm_clock_now_100ns();
            LCM_CHECK(lcm_decoder_decode(dec, es.packets[i].data.data(), static_cast<int32_t>(es.packets[i].data.size()), 0, es.packets[i].seq) == S_OK);
            if (!ds.WaitCount(i + 1, 1000)) dto = true;
            else dl.push_back((ds.frames.back().t_out - t0) / 1e4);
        }
        const double dcpu = CpuMs() - c0;
        lcm_decoder_close(dec);
        LCM_CHECK_MSG(!dto, "decoder %s did not emit frame %zu before the next input", Narrow(di.name).c_str(), dl.size());
        Stats s = MakeStats(dl);
        const char* dt = d == 0 ? "dec_hw" : "dec_sw";
        std::printf("    %s %s: %s\n", tag, dt, Narrow(di.name).c_str());
        LCM_CHECK(di.is_hardware == (d == 0 ? 1 : 0));
        snprintf(m, sizeof(m), "%s.%s_frame_ms_median", tag, dt); LCM_METRIC(m, s.median, "ms");
        snprintf(m, sizeof(m), "%s.%s_frame_ms_p95", tag, dt); LCM_METRIC(m, s.p95, "ms");
        snprintf(m, sizeof(m), "%s.%s_frame_ms_max", tag, dt); LCM_METRIC(m, s.max, "ms");
        snprintf(m, sizeof(m), "%s.%s_cpu_ms_per_frame", tag, dt); LCM_METRIC(m, dcpu / dl.size(), "ms");
    }
}

// Paced like a real receiver (one access unit every 33 ms): the decoder must emit
// every picture without waiting for the next access unit (1 in -> 1 out, no
// 2-frame bunching), the decoded sequence numbers must be consecutive.
// When picture i-1 is not out yet at the time AU i is due, the test holds AU i
// back and waits: a decoder that needs AU i to finish picture i-1 ("held") never
// delivers it, one whose worker thread is merely late (CPU starvation, first IDR)
// delivers it without further input ("slow", reported only). A systematically
// slow decoder fails the median latency check.
static void OneInOneOutCase(const char* tag, uint32_t enc_flags, uint32_t dec_flags) {
    if ((enc_flags & LCM_ENC_FLAG_REQUIRE_HW) && !HaveHwEncoder()) return;
    const int w = 1920, h = 1080, n = 150;
    EncSink es;
    lcm_encoder* enc = nullptr;
    lcm_encoder_config cfg = EncCfg(w, h, 4000, enc_flags);
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
    LCM_CHECK(EncodeSerial(enc, es, w, h, 0, n));
    lcm_encoder_close(enc);
    DecSink ds;
    ds.keep = false;
    lcm_decoder* dec = nullptr;
    LCM_CHECK_HR(lcm_decoder_create(dec_flags, 1, OnFrame, &ds, &dec));
    lcm_codec_info di{};
    lcm_decoder_get_info(dec, &di);
    Pacer pacer(30.0);
    int slow = 0, held = 0;
    std::vector<int64_t> t_in(static_cast<size_t>(n), 0);
    for (int i = 0; i < n; ++i) {
        pacer.Wait();
        if (i > 0 && ds.Count() < static_cast<size_t>(i)) {
            if (ds.WaitCount(static_cast<size_t>(i), 1000)) ++slow;
            else { ++held; std::printf("    picture %d not delivered without the next access unit\n", i - 1); }
        }
        t_in[static_cast<size_t>(i)] = lcm_clock_now_100ns();
        LCM_CHECK(lcm_decoder_decode(dec, es.packets[i].data.data(), static_cast<int32_t>(es.packets[i].data.size()), 0, es.packets[i].seq) == S_OK);
    }
    ds.WaitCount(n, 2000);
    lcm_decoder_close(dec);
    LCM_CHECK(ds.frames.size() == static_cast<size_t>(n));
    int gaps = 0, bunched = 0;
    std::vector<double> iv, lat;
    for (size_t i = 0; i < ds.frames.size(); ++i) {
        const Decoded& cur = ds.frames[i];
        if (cur.seq >= 0 && cur.seq < n) lat.push_back((cur.t_out - t_in[static_cast<size_t>(cur.seq)]) / 1e4);
        if (i == 0) continue;
        const Decoded& prev = ds.frames[i - 1];
        if (cur.seq != prev.seq + 1) ++gaps;
        const double d = (cur.t_out - prev.t_out) / 1e4;
        iv.push_back(d);
        // Bunched: two pictures emitted together although the later AU had been in
        // the decoder before the earlier picture came out.
        const bool both_inside = cur.seq >= 0 && cur.seq < n && t_in[static_cast<size_t>(cur.seq)] < prev.t_out;
        if (d < 8.0 && both_inside) ++bunched;
    }
    Stats st = MakeStats(iv);
    Stats sl = MakeStats(lat);
    std::printf("    %s: decoder %s (%s)\n", tag, Narrow(di.name).c_str(), di.is_hardware ? "HW" : "SW");
    char m[96];
    snprintf(m, sizeof(m), "%s.slow_outputs", tag); LCM_METRIC(m, slow, "frames");
    snprintf(m, sizeof(m), "%s.held_outputs", tag); LCM_METRIC(m, held, "frames");
    snprintf(m, sizeof(m), "%s.sequence_gaps", tag); LCM_METRIC(m, gaps, "count");
    snprintf(m, sizeof(m), "%s.bunched_outputs_lt8ms", tag); LCM_METRIC(m, bunched, "count");
    snprintf(m, sizeof(m), "%s.decode_latency_median", tag); LCM_METRIC(m, sl.median, "ms");
    snprintf(m, sizeof(m), "%s.decode_latency_max", tag); LCM_METRIC(m, sl.max, "ms");
    snprintf(m, sizeof(m), "%s.output_interval_median", tag); LCM_METRIC(m, st.median, "ms");
    snprintf(m, sizeof(m), "%s.output_interval_p95", tag); LCM_METRIC(m, st.p95, "ms");
    if (slow > 0) std::printf("    NOTE %s: %d pictures took longer than one frame interval (delivered without further input)\n", tag, slow);
    LCM_CHECK_MSG(held == 0, "%d pictures were only delivered after the next access unit", held);
    LCM_CHECK_MSG(gaps == 0, "%d sequence gaps", gaps);
    LCM_CHECK_MSG(bunched <= 2, "%d outputs arrived < 8 ms after the previous one", bunched);
    LCM_CHECK_MSG(sl.median < 33.3, "median decode latency %.1f ms exceeds one frame interval", sl.median);
}
LCM_TEST("codec.decoder_one_in_one_out_hw") { OneInOneOutCase("dec1to1_hw", LCM_ENC_FLAG_PREFER_HW, LCM_DEC_FLAG_PREFER_HW); }
LCM_TEST("codec.decoder_one_in_one_out_sw") { OneInOneOutCase("dec1to1_sw", LCM_ENC_FLAG_PREFER_HW, LCM_DEC_FLAG_FORCE_SW); }
LCM_TEST("codec.decoder_one_in_one_out_swenc") { OneInOneOutCase("dec1to1_swenc", LCM_ENC_FLAG_FORCE_SW, LCM_DEC_FLAG_PREFER_HW); }

LCM_TEST("codec.latency_serial_hw") { SerialLatencyCase("lat_hw", true); }
LCM_TEST("codec.latency_serial_sw") { SerialLatencyCase("lat_sw", false); }

static void ForceKeyCase(bool hw) {
    if (hw && !HaveHwEncoder()) return;
    EncSink es;
    lcm_encoder* enc = nullptr;
    lcm_encoder_config cfg = EncCfg(1280, 720, 4000, hw ? LCM_ENC_FLAG_REQUIRE_HW : LCM_ENC_FLAG_FORCE_SW, 300);
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
    LCM_CHECK(EncodeSerial(enc, es, 1280, 720, 0, 45, 20));
    lcm_encoder_close(enc);
    LCM_CHECK(es.packets.size() == 45);
    for (size_t i = 0; i < es.packets.size(); ++i) {
        const Packet& p = es.packets[i];
        LCM_CHECK_MSG(p.seq == static_cast<int64_t>(i), "packet %zu has seq %lld", i, p.seq);
        const auto t = NalTypes(p.data.data(), p.data.size());
        const bool key = (p.flags & LCM_PACKET_FLAG_KEYFRAME) != 0;
        const bool expect_key = i == 0 || i == 20;
        LCM_CHECK_MSG(key == expect_key, "packet %zu keyframe flag %d", i, key ? 1 : 0);
        LCM_CHECK_MSG(Has(t, 5) == expect_key, "packet %zu IDR NAL presence", i);
        if (expect_key) {
            LCM_CHECK_MSG(Has(t, 7) && Has(t, 8), "packet %zu lacks SPS/PPS", i);
            // SPS and PPS must precede the IDR slice.
            const auto pos5 = std::find(t.begin(), t.end(), 5) - t.begin();
            const auto pos7 = std::find(t.begin(), t.end(), 7) - t.begin();
            const auto pos8 = std::find(t.begin(), t.end(), 8) - t.begin();
            LCM_CHECK(pos7 < pos5 && pos8 < pos5);
        }
    }
}
LCM_TEST("codec.force_keyframe_hw") { ForceKeyCase(true); }
LCM_TEST("codec.force_keyframe_sw") { ForceKeyCase(false); }

// Loss: drop one P frame. Policy: the decoder detects the gap in frame_num,
// raises needs_keyframe, refuses (S_FALSE) every access unit until the next
// IDR and never shows a picture predicted from a missing reference.
static void LossCase(uint32_t dec_flags) {
    EncSink es;
    lcm_encoder* enc = nullptr;
    lcm_encoder_config cfg = EncCfg(1280, 720, 4000, LCM_ENC_FLAG_PREFER_HW, 300);
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
    LCM_CHECK(EncodeSerial(enc, es, 1280, 720, 0, 60, 40));
    lcm_encoder_close(enc);
    LCM_CHECK(es.packets.size() == 60 && (es.packets[40].flags & LCM_PACKET_FLAG_KEYFRAME));
    auto feed = [&](lcm_decoder* d, size_t i) {
        const Packet& p = es.packets[i];
        return lcm_decoder_decode(d, p.data.data(), static_cast<int32_t>(p.data.size()), p.capture, p.seq);
    };
    {
        DecSink ds;
        lcm_decoder* dec = nullptr;
        LCM_CHECK_HR(lcm_decoder_create(dec_flags, 1, OnFrame, &ds, &dec));
        LCM_CHECK(lcm_decoder_needs_keyframe(dec) == 1); // at start
        for (size_t i = 0; i < 10; ++i) LCM_CHECK(feed(dec, i) == S_OK);
        LCM_CHECK(lcm_decoder_needs_keyframe(dec) == 0);
        LCM_CHECK(ds.WaitCount(10, 2000));
        // packet 10 is lost
        for (size_t i = 11; i < 40; ++i) LCM_CHECK_MSG(feed(dec, i) == S_FALSE, "P frame %zu after loss must be refused", i);
        LCM_CHECK(lcm_decoder_needs_keyframe(dec) == 1);
        Sleep(100);
        LCM_CHECK_MSG(ds.Count() == 10, "decoder emitted %zu frames, expected 10 (no frames from broken references)", ds.Count());
        // Fed one at a time like a paced receiver (the decoder refuses bursts > 16 AUs).
        for (size_t i = 40; i < 60; ++i) {
            LCM_CHECK_MSG(feed(dec, i) == S_OK, "packet %zu after IDR refused", i);
            LCM_CHECK(ds.WaitCount(10 + (i - 40) + 1, 2000));
        }
        LCM_CHECK(ds.WaitCount(30, 2000));
        LCM_CHECK(lcm_decoder_needs_keyframe(dec) == 0);
        lcm_decoder_close(dec);
        // Recovered pictures are correct.
        double worst = 99;
        for (auto& d : ds.frames) {
            if (d.seq < 40) continue;
            lcm_frame* src = MakeFrame(1280, 720, d.seq);
            worst = std::min(worst, PsnrY(src, d.frame));
            lcm_frame_release(src);
        }
        LCM_METRIC("loss.recovered_psnr_min", worst, "dB");
        LCM_CHECK(worst > 30.0);
    }
    {
        // Start in the middle of a GOP.
        DecSink ds;
        lcm_decoder* dec = nullptr;
        LCM_CHECK_HR(lcm_decoder_create(dec_flags, 1, OnFrame, &ds, &dec));
        for (size_t i = 5; i < 40; ++i) LCM_CHECK(feed(dec, i) == S_FALSE);
        LCM_CHECK(lcm_decoder_needs_keyframe(dec) == 1);
        LCM_CHECK(feed(dec, 40) == S_OK);
        LCM_CHECK(lcm_decoder_needs_keyframe(dec) == 0);
        LCM_CHECK(ds.WaitCount(1, 2000));
        LCM_CHECK(ds.frames[0].seq == 40);
        lcm_decoder_close(dec);
    }
    {
        // Corrupted / truncated / garbage input does not stop the decoder.
        DecSink ds;
        lcm_decoder* dec = nullptr;
        LCM_CHECK_HR(lcm_decoder_create(dec_flags, 1, OnFrame, &ds, &dec));
        for (size_t i = 0; i < 5; ++i) feed(dec, i);
        std::vector<uint8_t> bad = es.packets[5].data;
        for (size_t k = 8; k < bad.size(); k += 7) bad[k] ^= 0x5A; // bit errors in the slice data
        lcm_decoder_decode(dec, bad.data(), static_cast<int32_t>(bad.size()), 0, 5);
        std::vector<uint8_t> half(es.packets[6].data.begin(), es.packets[6].data.begin() + es.packets[6].data.size() / 2);
        lcm_decoder_decode(dec, half.data(), static_cast<int32_t>(half.size()), 0, 6);
        std::vector<uint8_t> noise(5000);
        uint32_t st = 99;
        for (auto& b : noise) { st = st * 1103515245u + 12345u; b = static_cast<uint8_t>(st >> 16); }
        noise[0] = 0; noise[1] = 0; noise[2] = 0; noise[3] = 1; noise[4] = 0x41; // looks like a P slice
        lcm_decoder_decode(dec, noise.data(), static_cast<int32_t>(noise.size()), 0, 7);
        std::vector<uint8_t> idr_trunc(es.packets[0].data.begin(), es.packets[0].data.begin() + es.packets[0].data.size() / 3);
        lcm_decoder_decode(dec, idr_trunc.data(), static_cast<int32_t>(idr_trunc.size()), 0, 0);
        // Recovery with a valid IDR.
        Sleep(300); // let the worker finish the corrupted input
        const size_t before = ds.Count();
        for (size_t i = 40; i < 50; ++i) {
            LCM_CHECK(feed(dec, i) == S_OK);
            LCM_CHECK(ds.WaitCount(before + (i - 40) + 1, 2000));
        }
        LCM_CHECK(ds.WaitCount(before + 10, 3000));
        LCM_CHECK(lcm_decoder_needs_keyframe(dec) == 0);
        lcm_frame* src = MakeFrame(1280, 720, 49);
        const double p = PsnrY(src, ds.frames.back().frame);
        lcm_frame_release(src);
        LCM_METRIC("loss.after_corruption_psnr", p, "dB");
        LCM_CHECK(ds.frames.back().seq == 49 && p > 30.0);
        lcm_decoder_close(dec);
    }
}
LCM_TEST("codec.loss_recovery_dec_hw") { LossCase(LCM_DEC_FLAG_PREFER_HW); }
LCM_TEST("codec.loss_recovery_dec_sw") { LossCase(LCM_DEC_FLAG_FORCE_SW); }

LCM_TEST("codec.sticky_flags_rejected") {
    EncSink es;
    lcm_encoder* enc = nullptr;
    lcm_encoder_config cfg = EncCfg(640, 360, 2000, LCM_ENC_FLAG_PREFER_HW);
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
    lcm_frame* f = MakeFrame(640, 360, 0, LCM_FRAME_FLAG_DECODED);
    LCM_CHECK(lcm_encoder_encode(enc, f, 0) == E_ACCESSDENIED);
    lcm_frame_release(f);
    f = MakeFrame(640, 360, 0, LCM_FRAME_FLAG_COMPOSITED | LCM_FRAME_FLAG_TEST_PATTERN);
    LCM_CHECK(lcm_encoder_encode(enc, f, 0) == E_ACCESSDENIED);
    lcm_frame_release(f);
    Sleep(50);
    LCM_CHECK(es.Count() == 0);
    lcm_encoder_close(enc);

    cfg.flags |= LCM_ENC_FLAG_ALLOW_DERIVED;
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
    f = MakeFrame(640, 360, 0, LCM_FRAME_FLAG_DECODED);
    LCM_CHECK(lcm_encoder_encode(enc, f, 0) == S_OK);
    lcm_frame_release(f);
    LCM_CHECK(es.WaitCount(1, 2000));
    lcm_encoder_close(enc);

    for (uint32_t df : {static_cast<uint32_t>(LCM_DEC_FLAG_PREFER_HW), static_cast<uint32_t>(LCM_DEC_FLAG_FORCE_SW)}) {
        DecSink ds;
        lcm_decoder* dec = nullptr;
        LCM_CHECK_HR(lcm_decoder_create(df, 0xABCDEFull, OnFrame, &ds, &dec));
        LCM_CHECK(lcm_decoder_decode(dec, es.packets[0].data.data(), static_cast<int32_t>(es.packets[0].data.size()), 1234, 0) == S_OK);
        LCM_CHECK(ds.WaitCount(1, 2000));
        lcm_frame_info fi{};
        lcm_frame_get_info(ds.frames[0].frame, &fi);
        LCM_CHECK((fi.flags & LCM_FRAME_FLAG_DECODED) != 0);
        LCM_CHECK(fi.origin_id == 0xABCDEFull && fi.capture_100ns == 1234 && fi.width == 640 && fi.height == 360);
        // A decoded frame can never be fed back into a product encoder.
        lcm_encoder* enc2 = nullptr;
        lcm_encoder_config c2 = EncCfg(640, 360, 2000, LCM_ENC_FLAG_FORCE_SW);
        EncSink es2;
        LCM_CHECK_HR(lcm_encoder_create(&c2, OnPacket, &es2, &enc2));
        LCM_CHECK(lcm_encoder_encode(enc2, ds.frames[0].frame, 0) == E_ACCESSDENIED);
        lcm_encoder_close(enc2);
        lcm_decoder_close(dec);
    }
}

static void BitrateCase(const char* tag, bool hw) {
    if (hw && !HaveHwEncoder()) return;
    const int w = 1920, h = 1080;
    EncSink es;
    lcm_encoder* enc = nullptr;
    lcm_encoder_config cfg = EncCfg(w, h, 8000, hw ? LCM_ENC_FLAG_REQUIRE_HW : LCM_ENC_FLAG_FORCE_SW);
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
    Pacer pacer(30.0);
    const int per = 120; // 4 s per phase
    lcm_result set_hr = S_OK;
    DropCheck drop;
    for (int i = 0; i < 2 * per; ++i) {
        if (i == per) {
            const int64_t ts = lcm_clock_now_100ns();
            set_hr = lcm_encoder_set_bitrate(enc, 2000);
            char mn[96];
            snprintf(mn, sizeof(mn), "%s.set_bitrate_call_ms", tag);
            LCM_METRIC(mn, (lcm_clock_now_100ns() - ts) / 1e4, "ms");
        }
        lcm_frame* f = MakeFrame(w, h, i, LCM_FRAME_FLAG_TEST_PATTERN, h / 12);
        pacer.Wait();
        lcm_frame_set_meta(f, lcm_clock_now_100ns(), i, 1, LCM_FRAME_FLAG_TEST_PATTERN);
        drop.BeforeSubmit(es);
        LCM_CHECK_HR(lcm_encoder_encode(enc, f, 0));
        lcm_frame_release(f);
    }
    es.WaitCount(2 * per, 3000);
    lcm_encoder_close(enc);
    const DropCheck::Result dr = drop.Analyse(tag, es.packets);
    LCM_CHECK_HR(set_hr);
    // Windows exclude the first second of each phase (initial IDR / adaptation).
    // The encoder timestamps the frames it encodes (a dropped frame leaves no time
    // gap), so the rate is per encoded frame at 30 fps.
    size_t b1 = 0, b2 = 0, n1 = 0, n2 = 0;
    for (auto& p : es.packets) {
        if (p.seq >= 30 && p.seq < per) { b1 += p.data.size(); ++n1; }
        if (p.seq >= per + 30) { b2 += p.data.size(); ++n2; }
    }
    double switch_lat = 0;
    for (auto& p : es.packets)
        if (p.seq >= per && p.seq < per + 5) switch_lat = std::max(switch_lat, (p.t_out - p.capture) / 1e4);
    // Restart path (S_FALSE): the old session is drained, frames already queued in
    // the encoder (at most 2, see DropCheck) are encoded by the new session, which
    // must start with an IDR: the first packet of a frame submitted after the
    // switch, or a keyframe among the up to 2 frames queued before it.
    bool idr_after_switch = false;
    for (auto& p : es.packets) {
        if (p.seq < per - 2) continue;
        idr_after_switch = (p.flags & LCM_PACKET_FLAG_KEYFRAME) != 0;
        if (idr_after_switch || p.seq >= per) break;
    }
    const double k1 = n1 ? b1 * 8.0 / (n1 / 30.0) / 1000.0 : 0;
    const double k2 = n2 ? b2 * 8.0 / (n2 / 30.0) / 1000.0 : 0;
    char m[96];
    snprintf(m, sizeof(m), "%s.kbps_at_8000", tag); LCM_METRIC(m, k1, "kbps");
    snprintf(m, sizeof(m), "%s.kbps_at_2000", tag); LCM_METRIC(m, k2, "kbps");
    snprintf(m, sizeof(m), "%s.set_bitrate_live", tag); LCM_METRIC(m, set_hr == S_OK ? 1 : 0, "bool");
    snprintf(m, sizeof(m), "%s.max_latency_around_switch", tag); LCM_METRIC(m, switch_lat, "ms");
    snprintf(m, sizeof(m), "%s.enc_latency_drops", tag); LCM_METRIC(m, dr.latency_drops, "frames");
    snprintf(m, sizeof(m), "%s.pacer_late_max", tag); LCM_METRIC(m, pacer.LateMaxMs(), "ms");
    // Frames may only be missing where the encoder's latency bound dropped them.
    LCM_CHECK_MSG(dr.unexplained == 0, "%d frames lost (%zu of %d packets)", dr.unexplained, es.packets.size(), 2 * per);
    if (set_hr == S_FALSE) LCM_CHECK_MSG(idr_after_switch, "reconfigured encoder must start with an IDR");
    // A thinned stream is not comparable with the reference: the content moves
    // further between the encoded frames, so each costs more bits.
    const size_t window = static_cast<size_t>(per - 30);
    if (n1 < window * 9 / 10 || n2 < window * 9 / 10) {
        std::printf("    SKIP %s rate checks: encoder thinned the measurement windows (%zu, %zu of %zu frames encoded)\n", tag, n1, n2, window);
        return;
    }
    LCM_CHECK_MSG(k1 > 8000 * 0.6 && k1 < 8000 * 1.3, "8 Mbps phase measured %.0f kbps", k1);
    // Reference: a fresh 2 Mbps encoder on the same content (the noise band makes
    // the content hard, so absolute 2 Mbps may not be reachable by every encoder).
    EncSink ref;
    lcm_encoder* renc = nullptr;
    lcm_encoder_config rc = EncCfg(w, h, 2000, cfg.flags);
    LCM_CHECK_HR(lcm_encoder_create(&rc, OnPacket, &ref, &renc));
    LCM_CHECK(EncodeSerial(renc, ref, w, h, 0, per, -1, h / 12));
    lcm_encoder_close(renc);
    size_t br = 0;
    for (auto& p : ref.packets) if (p.seq >= 30) br += p.data.size();
    const double kr = br * 8.0 / ((per - 30) / 30.0) / 1000.0;
    snprintf(m, sizeof(m), "%s.kbps_fresh_2000_reference", tag); LCM_METRIC(m, kr, "kbps");
    LCM_CHECK_MSG(k2 > kr * 0.75 && k2 < kr * 1.25, "after switch %.0f kbps vs fresh 2 Mbps encoder %.0f kbps", k2, kr);
    LCM_CHECK_MSG(k2 < 2000 * 1.5 && k1 > 2.5 * k2, "2 Mbps phase measured %.0f kbps (8 Mbps phase %.0f)", k2, k1);
}
LCM_TEST("codec.bitrate_change_hw") { BitrateCase("br_hw", true); }

// Congestion control may change the rate often: the stream must keep flowing.
static void RepeatedBitrateCase(const char* tag, bool hw) {
    if (hw && !HaveHwEncoder()) return;
    const int w = 1920, h = 1080, n = 150;
    EncSink es;
    lcm_encoder* enc = nullptr;
    lcm_encoder_config cfg = EncCfg(w, h, 6000, hw ? LCM_ENC_FLAG_REQUIRE_HW : LCM_ENC_FLAG_FORCE_SW);
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
    const int rates[] = {3000, 4500, 2000, 8000, 5000};
    Pacer pacer(30.0);
    int changes = 0;
    DropCheck drop;
    for (int i = 0; i < n; ++i) {
        if (i > 0 && i % 6 == 0) { LCM_CHECK_HR(lcm_encoder_set_bitrate(enc, rates[changes % 5])); ++changes; }
        lcm_frame* f = MakeFrame(w, h, i);
        pacer.Wait();
        lcm_frame_set_meta(f, lcm_clock_now_100ns(), i, 1, LCM_FRAME_FLAG_TEST_PATTERN);
        drop.BeforeSubmit(es);
        const HRESULT hr = lcm_encoder_encode(enc, f, 0);
        lcm_frame_release(f);
        LCM_CHECK_HR(hr);
    }
    es.WaitCount(n, 2000);
    lcm_encoder_close(enc);
    const DropCheck::Result dr = drop.Analyse(tag, es.packets);
    double worst = 0;
    for (auto& p : es.packets) worst = std::max(worst, (p.t_out - p.capture) / 1e4);
    char m[96];
    snprintf(m, sizeof(m), "%s.packets_of_150_with_24_changes", tag); LCM_METRIC(m, es.packets.size(), "packets");
    snprintf(m, sizeof(m), "%s.max_latency", tag); LCM_METRIC(m, worst, "ms");
    LCM_CHECK_MSG(dr.unexplained == 0, "%d frames lost (%zu packets of %d)", dr.unexplained, es.packets.size(), n);
    LCM_CHECK_MSG(es.packets.size() >= static_cast<size_t>(n / 2), "only %zu packets of %d", es.packets.size(), n);
    // Every packet is decodable in order.
    DecSink ds;
    ds.keep = false;
    lcm_decoder* dec = nullptr;
    LCM_CHECK_HR(lcm_decoder_create(LCM_DEC_FLAG_PREFER_HW, 1, OnFrame, &ds, &dec));
    int refused = 0;
    for (size_t i = 0; i < es.packets.size(); ++i) {
        if (lcm_decoder_decode(dec, es.packets[i].data.data(), static_cast<int32_t>(es.packets[i].data.size()), 0, es.packets[i].seq) != S_OK) ++refused;
        else ds.WaitCount(i + 1 - refused, 1000);
    }
    lcm_decoder_close(dec);
    snprintf(m, sizeof(m), "%s.decoder_refused", tag); LCM_METRIC(m, refused, "packets");
    LCM_CHECK_MSG(refused == 0, "%d packets refused by the decoder (broken reference chain at a switch)", refused);
}
// After a bitrate change the picture quality must match a fresh encoder at that rate.
static double MeanPsnr(const std::vector<Packet>& packets, int w, int h, int64_t from_seq) {
    DecSink ds;
    lcm_decoder* dec = nullptr;
    if (FAILED(lcm_decoder_create(LCM_DEC_FLAG_FORCE_SW, 1, OnFrame, &ds, &dec))) return 0;
    for (size_t i = 0; i < packets.size(); ++i) {
        lcm_decoder_decode(dec, packets[i].data.data(), static_cast<int32_t>(packets[i].data.size()), 0, packets[i].seq);
        ds.WaitCount(i + 1, 1000);
    }
    lcm_decoder_close(dec);
    double sum = 0;
    int n = 0;
    for (auto& d : ds.frames) {
        if (d.seq < from_seq) continue;
        lcm_frame* src = MakeFrame(w, h, d.seq);
        const double pv = PsnrY(src, d.frame);
        sum += pv;
        lcm_frame_release(src);
        ++n;
    }
    return n ? sum / n : 0;
}
static void BitrateQualityCase(const char* tag, bool hw) {
    if (hw && !HaveHwEncoder()) return;
    const int w = 1920, h = 1080;
    EncSink a, b;
    lcm_encoder* enc = nullptr;
    lcm_encoder_config cfg = EncCfg(w, h, 8000, hw ? LCM_ENC_FLAG_REQUIRE_HW : LCM_ENC_FLAG_FORCE_SW);
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &a, &enc));
    LCM_CHECK(EncodeSerial(enc, a, w, h, 0, 60));
    LCM_CHECK_HR(lcm_encoder_set_bitrate(enc, 1500));
    LCM_CHECK(EncodeSerial(enc, a, w, h, 60, 120));
    lcm_encoder_close(enc);
    cfg.bitrate_kbps = 1500;
    LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &b, &enc));
    LCM_CHECK(EncodeSerial(enc, b, w, h, 0, 180));
    lcm_encoder_close(enc);
    const double pa = MeanPsnr(a.packets, w, h, 120);
    const double pb = MeanPsnr(b.packets, w, h, 120);
    char m[96];
    snprintf(m, sizeof(m), "%s.psnr_after_switch_to_1500", tag); LCM_METRIC(m, pa, "dB");
    snprintf(m, sizeof(m), "%s.psnr_fresh_1500", tag); LCM_METRIC(m, pb, "dB");
    LCM_CHECK_MSG(pa > pb - 1.5, "quality after the switch %.2f dB vs fresh encoder %.2f dB", pa, pb);
}
LCM_TEST("codec.bitrate_change_quality_hw") { BitrateQualityCase("brq_hw", true); }
LCM_TEST("codec.bitrate_change_quality_sw") { BitrateQualityCase("brq_sw", false); }

LCM_TEST("codec.bitrate_change_repeated_hw") { RepeatedBitrateCase("brrep_hw", true); }
LCM_TEST("codec.bitrate_change_repeated_sw") { RepeatedBitrateCase("brrep_sw", false); }
LCM_TEST("codec.bitrate_change_sw") { BitrateCase("br_sw", false); }

static void ResolutionChangeCase(uint32_t dec_flags) {
    struct Seg { int w, h; };
    const Seg segs[] = {{1920, 1080}, {1280, 720}, {1920, 1080}, {640, 360}};
    std::vector<Packet> all;
    int64_t base = 0;
    for (auto& s : segs) {
        EncSink es;
        lcm_encoder* enc = nullptr;
        lcm_encoder_config cfg = EncCfg(s.w, s.h, 4000, LCM_ENC_FLAG_PREFER_HW);
        LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
        LCM_CHECK(EncodeSerial(enc, es, s.w, s.h, 0, 8));
        lcm_encoder_close(enc);
        for (auto& p : es.packets) { p.seq += base; all.push_back(p); }
        base += 100;
    }
    DecSink ds;
    lcm_decoder* dec = nullptr;
    LCM_CHECK_HR(lcm_decoder_create(dec_flags, 1, OnFrame, &ds, &dec));
    for (size_t i = 0; i < all.size(); ++i) {
        const Packet& p = all[i];
        LCM_CHECK_MSG(lcm_decoder_decode(dec, p.data.data(), static_cast<int32_t>(p.data.size()), 0, p.seq) == S_OK, "packet %zu refused", i);
        LCM_CHECK_MSG(ds.WaitCount(i + 1, 2000), "no output for packet %zu", i);
    }
    LCM_CHECK(ds.WaitCount(all.size(), 3000));
    lcm_decoder_close(dec);
    LCM_CHECK(ds.frames.size() == all.size());
    double worst = 99;
    for (auto& d : ds.frames) {
        const Seg& s = segs[d.seq / 100];
        lcm_frame_info fi{};
        lcm_frame_get_info(d.frame, &fi);
        LCM_CHECK_MSG(fi.width == s.w && fi.height == s.h, "frame seq %lld is %dx%d, expected %dx%d", d.seq, fi.width, fi.height, s.w, s.h);
        lcm_frame* src = MakeFrame(s.w, s.h, d.seq % 100);
        worst = std::min(worst, PsnrY(src, d.frame));
        lcm_frame_release(src);
    }
    LCM_METRIC(dec_flags & LCM_DEC_FLAG_FORCE_SW ? "reschange_sw.psnr_min" : "reschange_hw.psnr_min", worst, "dB");
    LCM_CHECK(worst > 30.0);
}
LCM_TEST("codec.resolution_change_dec_hw") { ResolutionChangeCase(LCM_DEC_FLAG_PREFER_HW); }
LCM_TEST("codec.resolution_change_dec_sw") { ResolutionChangeCase(LCM_DEC_FLAG_FORCE_SW); }

// lcm_encoder_close racing a set_bitrate / encode / get_info issued on other threads
// at the same moment: close must wait for them (or they fail with MF_E_SHUTDOWN),
// never crash or deliver callbacks afterwards. Handles are validated against a
// registry, so even a call that starts after close returned is refused.
static void CloseRaceCase(bool hw) {
    if (hw && !HaveHwEncoder()) return;
    const int w = 1280, h = 720;
    int shutdown_seen = 0, completed = 0;
    for (int round = 0; round < 20; ++round) {
        EncSink es;
        lcm_encoder* enc = nullptr;
        lcm_encoder_config cfg = EncCfg(w, h, 4000, hw ? LCM_ENC_FLAG_REQUIRE_HW : LCM_ENC_FLAG_FORCE_SW);
        LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
        LCM_CHECK(EncodeSerial(enc, es, w, h, 0, 3));
        lcm_frame* f = MakeFrame(w, h, 3);
        std::atomic<int> go{0};
        HRESULT r1 = E_FAIL, r2 = E_FAIL, r3 = E_FAIL;
        std::thread t1([&] { while (!go.load()) {} r1 = lcm_encoder_set_bitrate(enc, 1000 + 300 * round); });
        std::thread t2([&] { while (!go.load()) {} r2 = lcm_encoder_encode(enc, f, 0); });
        std::thread t3([&] { while (!go.load()) {} lcm_codec_info info{}; r3 = lcm_encoder_get_info(enc, &info); });
        go.store(1);
        // Vary the overlap: close immediately .. ~2 ms later (calls in flight).
        const int64_t until = lcm_clock_now_100ns() + (round % 5) * 5000;
        while (lcm_clock_now_100ns() < until) {}
        lcm_encoder_close(enc);
        t1.join();
        t2.join();
        t3.join();
        lcm_frame_release(f);
        for (HRESULT r : {r1, r2, r3}) {
            LCM_CHECK_MSG(r == S_OK || r == S_FALSE || r == MF_E_SHUTDOWN || r == E_ABORT, "round %d: call returned 0x%08X", round, static_cast<unsigned>(r));
            if (r == MF_E_SHUTDOWN || r == E_ABORT) ++shutdown_seen; else ++completed;
        }
        const size_t n = es.Count();
        Sleep(30);
        LCM_CHECK_MSG(es.Count() == n, "round %d: callback after close", round);
        (void)n;
        // Calls on the closed handle are refused, not use-after-free.
        LCM_CHECK(lcm_encoder_set_bitrate(enc, 2000) == MF_E_SHUTDOWN);
        lcm_encoder_close(enc); // double close is ignored
    }
    std::printf("    close race (%s): %d calls completed, %d refused as shut down\n", hw ? "hw" : "sw", completed, shutdown_seen);
    LCM_CHECK_MSG(completed > 0 && shutdown_seen > 0, "race did not overlap (completed %d, refused %d)", completed, shutdown_seen);
}
LCM_TEST("codec.encoder_close_races_api_calls_hw") { CloseRaceCase(true); }
LCM_TEST("codec.encoder_close_races_api_calls_sw") { CloseRaceCase(false); }

LCM_TEST("codec.close_while_busy_50x") {
    // Prepare a packet stream for the decoders.
    EncSink src;
    {
        lcm_encoder* enc = nullptr;
        lcm_encoder_config cfg = EncCfg(1280, 720, 4000, LCM_ENC_FLAG_PREFER_HW);
        LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &src, &enc));
        LCM_CHECK(EncodeSerial(enc, src, 1280, 720, 0, 20));
        lcm_encoder_close(enc);
    }
    std::vector<lcm_frame*> frames;
    for (int i = 0; i < 6; ++i) frames.push_back(MakeFrame(1280, 720, i));
    PROCESS_MEMORY_COUNTERS_EX pm0{}, pm1{};
    DWORD h0 = 0, h1 = 0;
    int violations = 0;
    const bool hw = HaveHwEncoder();
    // Warm-up: private bytes still climb by ~25 MB between iterations 5 and 15
    // (DLLs, driver and Media Foundation pools; slower on a busy PC), then only
    // fluctuate, so the 50 measured iterations start after 15.
    const int warmup = 15;
    for (int it = 0; it < warmup + 50; ++it) {
        if (it == warmup) { // warm-up done (DLLs, driver caches)
            GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pm0), sizeof(pm0));
            GetProcessHandleCount(GetCurrentProcess(), &h0);
        }
        {
            EncSink es;
            lcm_encoder* enc = nullptr;
            lcm_encoder_config cfg = EncCfg(1280, 720, 4000, (hw && (it & 1)) ? LCM_ENC_FLAG_REQUIRE_HW : LCM_ENC_FLAG_FORCE_SW);
            LCM_CHECK_HR(lcm_encoder_create(&cfg, OnPacket, &es, &enc));
            for (auto* f : frames) LCM_CHECK_HR(lcm_encoder_encode(enc, f, 0));
            lcm_encoder_close(enc); // frames still queued / in flight
            es.closed = true;
            Sleep(it % 3);
            violations += es.after_close.load();
        }
        {
            DecSink ds;
            ds.keep = false;
            lcm_decoder* dec = nullptr;
            LCM_CHECK_HR(lcm_decoder_create((it & 1) ? LCM_DEC_FLAG_PREFER_HW : LCM_DEC_FLAG_FORCE_SW, 1, OnFrame, &ds, &dec));
            for (auto& p : src.packets) lcm_decoder_decode(dec, p.data.data(), static_cast<int32_t>(p.data.size()), 0, p.seq);
            lcm_decoder_close(dec);
            ds.closed = true;
            Sleep(it % 3);
            violations += ds.after_close.load();
        }
    }
    GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pm1), sizeof(pm1));
    GetProcessHandleCount(GetCurrentProcess(), &h1);
    for (auto* f : frames) lcm_frame_release(f);
    const double grow_mb = (static_cast<double>(pm1.PrivateUsage) - static_cast<double>(pm0.PrivateUsage)) / (1024.0 * 1024.0);
    LCM_METRIC("close50.private_bytes_growth", grow_mb, "MB");
    LCM_METRIC("close50.handle_growth", static_cast<double>(h1) - h0, "handles");
    LCM_CHECK_MSG(violations == 0, "%d callbacks ran after close returned", violations);
    LCM_CHECK_MSG(grow_mb < 40.0, "private bytes grew by %.1f MB over 50 iterations", grow_mb);
    // 25 hardware encoders are created here; see codec.encoder_create_keeps_no_handles.
    LCM_CHECK_MSG(static_cast<int>(h1) - static_cast<int>(h0) < 25, "handles grew from %lu to %lu", h0, h1);
}
