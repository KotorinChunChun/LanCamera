// Test pattern generator and measurement barcode tests. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "test_framework.h"
#include "lancamera_media.h"
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <random>
#include <string>
#include <vector>

namespace {

lcm_testsrc* MakeSrc(int w, int h, uint32_t tag, int fps = 30, lcm_frame_callback cb = nullptr, void* user = nullptr) {
    lcm_testsrc_config cfg{};
    cfg.width = w;
    cfg.height = h;
    cfg.fps_num = fps;
    cfg.fps_den = 1;
    cfg.source_tag = tag;
    cfg.origin_id = 0xABCD0001ull;
    wcscpy_s(cfg.label, L"試験ラベル Test");
    lcm_testsrc* s = nullptr;
    if (FAILED(lcm_testsrc_create(&cfg, cb, user, &s))) return nullptr;
    return s;
}

lcm_frame_info Info(const lcm_frame* f) {
    lcm_frame_info i{};
    lcm_frame_get_info(f, &i);
    return i;
}

// Copies src (NV12) into dst at pixel (x, y). x, y even.
void Paste(const lcm_frame* src, lcm_frame* dst, int x, int y) {
    const lcm_frame_info s = Info(src), d = Info(dst);
    for (int r = 0; r < s.height; ++r) std::memcpy(d.y + static_cast<size_t>(y + r) * d.stride + x, s.y + static_cast<size_t>(r) * s.stride, s.width);
    for (int r = 0; r < s.height / 2; ++r)
        std::memcpy(d.uv + static_cast<size_t>(y / 2 + r) * d.stride + x, s.uv + static_cast<size_t>(r) * s.stride, s.width);
}

// Simulates lossy compression: 3x3 box blur on luma plus uniform noise of +-amp.
void Degrade(lcm_frame* f, int amp, unsigned seed) {
    const lcm_frame_info i = Info(f);
    std::vector<uint8_t> copy(static_cast<size_t>(i.stride) * i.height);
    std::memcpy(copy.data(), i.y, copy.size());
    std::mt19937 rng(seed);
    std::uniform_int_distribution<int> noise(-amp, amp);
    for (int y = 1; y < i.height - 1; ++y)
        for (int x = 1; x < i.width - 1; ++x) {
            int sum = 0;
            for (int dy = -1; dy <= 1; ++dy)
                for (int dx = -1; dx <= 1; ++dx) sum += copy[static_cast<size_t>(y + dy) * i.stride + x + dx];
            const int v = sum / 9 + noise(rng);
            i.y[static_cast<size_t>(y) * i.stride + x] = static_cast<uint8_t>(std::clamp(v, 0, 255));
        }
}

bool ReadOk(const lcm_frame* f, const lcm_rect_f* region, int64_t seq, uint32_t tag, int64_t t, char* why, size_t why_n) {
    lcm_meter_result r{};
    const HRESULT hr = lcm_meter_read(f, region, &r);
    if (FAILED(hr) || !r.valid) {
        snprintf(why, why_n, "not valid (hr=0x%08X)", static_cast<unsigned>(hr));
        return false;
    }
    if (r.sequence != (seq & 0xFFFFFFFFll) || r.source_tag != (tag & 0xFFFF) || std::llabs(r.capture_100ns - t) > 10000) {
        snprintf(why, why_n, "mismatch seq %lld/%lld tag %u/%u dt %lld", static_cast<long long>(r.sequence), static_cast<long long>(seq), r.source_tag, tag,
                 static_cast<long long>(r.capture_100ns - t));
        return false;
    }
    return true;
}

double Percentile(std::vector<double> v, double p) {
    if (v.empty()) return 0;
    std::sort(v.begin(), v.end());
    return v[std::min(v.size() - 1, static_cast<size_t>(p * (v.size() - 1) + 0.5))];
}

} // namespace

LCM_TEST("meter.roundtrip_native_sizes") {
    const int sizes[][2] = {{1920, 1080}, {3840, 2160}, {1280, 720}};
    for (auto& sz : sizes) {
        lcm_testsrc* s = MakeSrc(sz[0], sz[1], 0xBEEF);
        LCM_CHECK(s);
        for (int64_t seq : {int64_t{0}, int64_t{12345}, int64_t{0xFFFFFFF0ll}, int64_t{0x123456789ll}}) {
            lcm_frame* f = nullptr;
            LCM_CHECK_HR(lcm_testsrc_render(s, seq, &f));
            const lcm_frame_info i = Info(f);
            LCM_CHECK(i.width == sz[0] && i.height == sz[1] && i.sequence == seq && i.origin_id == 0xABCD0001ull);
            LCM_CHECK((i.flags & LCM_FRAME_FLAG_TEST_PATTERN) && !(i.flags & LCM_FRAME_FLAG_PHYSICAL_CAPTURE));
            char why[160];
            const bool ok = ReadOk(f, nullptr, seq, 0xBEEF, i.capture_100ns, why, sizeof(why));
            lcm_frame_release(f);
            LCM_CHECK_MSG(ok, "%dx%d seq %lld: %s", sz[0], sz[1], static_cast<long long>(seq), why);
        }
        lcm_testsrc_close(s);
    }
}

LCM_TEST("meter.survives_downscale_to_320x180") {
    for (uint32_t scaler_flags : {0u, static_cast<uint32_t>(LCM_SCALER_FLAG_FORCE_CPU)}) {
        lcm_scaler* sc = nullptr;
        LCM_CHECK_HR(lcm_scaler_create(scaler_flags, &sc));
        for (auto sz : {std::pair{1920, 1080}, std::pair{3840, 2160}}) {
            lcm_testsrc* s = MakeSrc(sz.first, sz.second, 0x1234);
            LCM_CHECK(s);
            for (int64_t seq = 100; seq < 110; ++seq) {
                lcm_frame* f = nullptr;
                LCM_CHECK_HR(lcm_testsrc_render(s, seq, &f));
                lcm_frame* small = nullptr;
                LCM_CHECK_HR(lcm_scaler_process(sc, f, nullptr, 320, 180, &small));
                char why[160];
                const bool ok = ReadOk(small, nullptr, seq, 0x1234, Info(f).capture_100ns, why, sizeof(why));
                lcm_frame_release(small);
                lcm_frame_release(f);
                LCM_CHECK_MSG(ok, "gpu=%d %dx%d seq %lld: %s", lcm_scaler_is_gpu(sc), sz.first, sz.second, static_cast<long long>(seq), why);
            }
            lcm_testsrc_close(s);
        }
        lcm_scaler_close(sc);
    }
}

LCM_TEST("meter.reads_sub_region_layers") {
    lcm_testsrc* s = MakeSrc(1920, 1080, 0x0A0B);
    LCM_CHECK(s);
    lcm_scaler* sc = nullptr;
    LCM_CHECK_HR(lcm_scaler_create(0, &sc));
    struct Case { int w, h, x, y; } cases[] = {
        {960, 540, 960, 540},  // 2x2 split, bottom-right
        {640, 360, 102, 58},   // arbitrary even offset
        {480, 270, 1400, 780}, // picture-in-picture size
        {320, 180, 0, 0},      // smallest supported
        {640, 480, 600, 300},  // anisotropic stretch (4:3 layer)
    };
    for (const Case& c : cases) {
        lcm_frame* f = nullptr;
        LCM_CHECK_HR(lcm_testsrc_render(s, 777, &f));
        lcm_frame* layer = nullptr;
        LCM_CHECK_HR(lcm_scaler_process(sc, f, nullptr, c.w, c.h, &layer));
        lcm_frame* canvas = nullptr;
        LCM_CHECK_HR(lcm_frame_alloc(1920, 1080, &canvas));
        Paste(layer, canvas, c.x, c.y);
        const lcm_rect_f region{c.x / 1920.0f, c.y / 1080.0f, c.w / 1920.0f, c.h / 1080.0f};
        char why[160];
        const bool ok = ReadOk(canvas, &region, 777, 0x0A0B, Info(f).capture_100ns, why, sizeof(why));
        // Wrong region must not produce a reading.
        lcm_meter_result wrong{};
        const lcm_rect_f off{c.x >= 960 ? 0.0f : 0.5f, c.y >= 540 ? 0.0f : 0.5f, 0.5f, 0.5f};
        lcm_meter_read(canvas, &off, &wrong);
        lcm_frame_release(canvas);
        lcm_frame_release(layer);
        lcm_frame_release(f);
        LCM_CHECK_MSG(ok, "layer %dx%d at %d,%d: %s", c.w, c.h, c.x, c.y, why);
        LCM_CHECK_MSG(!wrong.valid, "reading from an empty region must be invalid");
    }
    lcm_scaler_close(sc);
    lcm_testsrc_close(s);
}

LCM_TEST("meter.survives_blur_and_noise") {
    lcm_testsrc* s = MakeSrc(1920, 1080, 0x5555);
    LCM_CHECK(s);
    lcm_scaler* sc = nullptr;
    LCM_CHECK_HR(lcm_scaler_create(0, &sc));
    for (int k = 0; k < 5; ++k) {
        lcm_frame* f = nullptr;
        LCM_CHECK_HR(lcm_testsrc_render(s, 4000 + k, &f));
        lcm_frame* small = nullptr;
        LCM_CHECK_HR(lcm_scaler_process(sc, f, nullptr, 320, 180, &small));
        Degrade(small, 30, 17u + k);
        Degrade(f, 40, 91u + k);
        char why[160];
        const bool ok_small = ReadOk(small, nullptr, 4000 + k, 0x5555, Info(f).capture_100ns, why, sizeof(why));
        LCM_CHECK_MSG(ok_small, "320x180 degraded: %s", why);
        const bool ok_big = ReadOk(f, nullptr, 4000 + k, 0x5555, Info(f).capture_100ns, why, sizeof(why));
        lcm_frame_release(small);
        lcm_frame_release(f);
        LCM_CHECK_MSG(ok_big, "1080p degraded: %s", why);
    }
    lcm_scaler_close(sc);
    lcm_testsrc_close(s);
}

LCM_TEST("meter.rejects_bad_checksum_and_non_barcodes") {
    lcm_testsrc* s = MakeSrc(1920, 1080, 0x7777);
    LCM_CHECK(s);
    // Flip each payload bit in turn (one cell at a time): every single-bit error must be rejected.
    int rejected = 0, total = 0;
    for (int bit = 0; bit < 128; bit += 7) {
        lcm_frame* f = nullptr;
        LCM_CHECK_HR(lcm_testsrc_render(s, 31337, &f));
        const lcm_frame_info i = Info(f);
        const int col = bit % 16, row = 1 + bit / 16;
        const int cx = 2 + col, cy = 2 + row; // image cells (see cap_barcode.h)
        const int x0 = cx * 1920 / 80, x1 = (cx + 1) * 1920 / 80, y0 = cy * 1080 / 45, y1 = (cy + 1) * 1080 / 45;
        const uint8_t old = i.y[static_cast<size_t>((y0 + y1) / 2) * i.stride + (x0 + x1) / 2];
        const uint8_t inv = old > 128 ? 16 : 235;
        for (int y = y0; y < y1; ++y) std::memset(i.y + static_cast<size_t>(y) * i.stride + x0, inv, x1 - x0);
        lcm_meter_result r{};
        lcm_meter_read(f, nullptr, &r);
        ++total;
        if (!r.valid) ++rejected;
        lcm_frame_release(f);
    }
    LCM_CHECK_MSG(rejected == total, "%d of %d single-bit errors rejected", rejected, total);
    // Black frame, mid grey, random noise: never valid.
    lcm_frame* f = nullptr;
    LCM_CHECK_HR(lcm_frame_alloc(1920, 1080, &f));
    lcm_meter_result r{};
    lcm_meter_read(f, nullptr, &r);
    LCM_CHECK(!r.valid);
    const lcm_frame_info i = Info(f);
    std::mt19937 rng(5);
    int false_pos = 0;
    for (int trial = 0; trial < 50; ++trial) {
        for (int y = 0; y < i.height / 4; ++y)
            for (int x = 0; x < i.width / 3; ++x) i.y[static_cast<size_t>(y) * i.stride + x] = (rng() & 1) ? 235 : 16;
        lcm_meter_read(f, nullptr, &r);
        false_pos += r.valid;
    }
    lcm_frame_release(f);
    LCM_CHECK_MSG(false_pos == 0, "%d false positives on noise", false_pos);
    lcm_testsrc_close(s);
}

LCM_TEST("meter.survives_h264_1mbps") {
    // Uses the H.264 encoder/decoder of this library when they are available.
    lcm_testsrc* s = MakeSrc(1920, 1080, 0x4242);
    LCM_CHECK(s);
    struct Ctx {
        std::mutex m;
        std::vector<std::vector<uint8_t>> packets;
        std::vector<int64_t> times, seqs;
        std::vector<lcm_frame*> decoded;
    } ctx;
    lcm_encoder_config ec{};
    ec.width = 1920;
    ec.height = 1080;
    ec.fps_num = 30;
    ec.fps_den = 1;
    ec.bitrate_kbps = 1000;
    ec.gop_frames = 60;
    ec.flags = LCM_ENC_FLAG_PREFER_HW;
    lcm_encoder* enc = nullptr;
    auto on_packet = [](void* u, const uint8_t* d, int32_t n, int64_t t, int64_t seq, uint32_t) {
        auto* c = static_cast<Ctx*>(u);
        std::lock_guard<std::mutex> l(c->m);
        c->packets.emplace_back(d, d + n);
        c->times.push_back(t);
        c->seqs.push_back(seq);
    };
    if (FAILED(lcm_encoder_create(&ec, on_packet, &ctx, &enc))) {
        std::printf("    (encoder unavailable: skipped)\n");
        lcm_testsrc_close(s);
        return;
    }
    lcm_decoder* dec = nullptr;
    auto on_frame = [](void* u, lcm_frame* f) {
        auto* c = static_cast<Ctx*>(u);
        lcm_frame_addref(f);
        std::lock_guard<std::mutex> l(c->m);
        c->decoded.push_back(f);
    };
    if (FAILED(lcm_decoder_create(LCM_DEC_FLAG_PREFER_HW, 9, on_frame, &ctx, &dec))) {
        std::printf("    (decoder unavailable: skipped)\n");
        lcm_encoder_close(enc);
        lcm_testsrc_close(s);
        return;
    }
    const int n = 90;
    std::vector<int64_t> cap_time(n);
    for (int k = 0; k < n; ++k) {
        lcm_frame* f = nullptr;
        LCM_CHECK_HR(lcm_testsrc_render(s, k, &f));
        cap_time[k] = Info(f).capture_100ns;
        lcm_encoder_encode(enc, f, k == 0);
        lcm_frame_release(f);
        std::vector<std::vector<uint8_t>> pk;
        std::vector<int64_t> tt, ss;
        {
            std::lock_guard<std::mutex> l(ctx.m);
            pk.swap(ctx.packets);
            tt.swap(ctx.times);
            ss.swap(ctx.seqs);
        }
        for (size_t p = 0; p < pk.size(); ++p) lcm_decoder_decode(dec, pk[p].data(), static_cast<int32_t>(pk[p].size()), tt[p], ss[p]);
        Sleep(30); // real-time pacing so rate control behaves as in the product
    }
    Sleep(300);
    lcm_encoder_close(enc);
    lcm_decoder_close(dec);
    int read = 0, valid = 0, valid_small = 0;
    lcm_scaler* sc = nullptr;
    LCM_CHECK_HR(lcm_scaler_create(0, &sc));
    for (lcm_frame* f : ctx.decoded) {
        ++read;
        lcm_meter_result r{};
        lcm_meter_read(f, nullptr, &r);
        if (r.valid && r.source_tag == 0x4242 && r.sequence >= 0 && r.sequence < n && std::llabs(r.capture_100ns - cap_time[r.sequence]) <= 10000) ++valid;
        // Also after downscaling the decoded frame to 320x180.
        lcm_frame* small = nullptr;
        if (SUCCEEDED(lcm_scaler_process(sc, f, nullptr, 320, 180, &small))) {
            lcm_meter_result r2{};
            lcm_meter_read(small, nullptr, &r2);
            if (r2.valid && r.valid && r2.sequence == r.sequence && r2.capture_100ns == r.capture_100ns) ++valid_small;
            lcm_frame_release(small);
        }
        lcm_frame_release(f);
    }
    lcm_scaler_close(sc);
    LCM_METRIC("meter.h264_1mbps_then_320x180_valid_ratio", read ? 100.0 * valid_small / read : 0.0, "%");
    LCM_CHECK_MSG(valid_small >= read * 95 / 100, "%d of %d readable after 320x180", valid_small, read);
    LCM_METRIC("meter.h264_1mbps_decoded_frames", read, "frames");
    LCM_METRIC("meter.h264_1mbps_valid_ratio", read ? 100.0 * valid / read : 0.0, "%");
    lcm_testsrc_close(s);
    // The frame count depends on the codec (rate control may drop frames); readability must not.
    LCM_CHECK_MSG(read >= 20, "only %d frames decoded", read);
    LCM_CHECK_MSG(valid >= read * 95 / 100, "%d of %d decoded frames readable", valid, read);
}

namespace {
struct PaceCtx {
    std::mutex m;
    std::vector<int64_t> arrivals;
    std::vector<int64_t> seqs;
    std::atomic<int> bad_flags{0};
};
void LCM_CALL OnPaceFrame(void* u, lcm_frame* f) {
    auto* c = static_cast<PaceCtx*>(u);
    const int64_t now = lcm_clock_now_100ns();
    lcm_frame_info i{};
    lcm_frame_get_info(f, &i);
    if (!(i.flags & LCM_FRAME_FLAG_TEST_PATTERN) || i.origin_id != 0xABCD0001ull) c->bad_flags++;
    std::lock_guard<std::mutex> l(c->m);
    c->arrivals.push_back(now);
    c->seqs.push_back(i.sequence);
}
} // namespace

LCM_TEST("testsrc.pacing_30fps_3s") {
    PaceCtx ctx;
    lcm_testsrc* s = MakeSrc(1920, 1080, 1, 30, OnPaceFrame, &ctx);
    LCM_CHECK(s);
    LCM_CHECK_HR(lcm_testsrc_start(s));
    Sleep(3000);
    LCM_CHECK_HR(lcm_testsrc_stop(s));
    size_t after_stop;
    {
        std::lock_guard<std::mutex> l(ctx.m);
        after_stop = ctx.arrivals.size();
    }
    Sleep(100);
    lcm_testsrc_close(s);
    const size_t n = ctx.arrivals.size();
    std::vector<double> iv;
    for (size_t k = 1; k < n; ++k) iv.push_back((ctx.arrivals[k] - ctx.arrivals[k - 1]) / 10000.0);
    std::vector<double> jitter;
    for (double v : iv) jitter.push_back(std::fabs(v - 1000.0 / 30));
    LCM_METRIC("testsrc.1080p30_frames_in_3s", n, "frames");
    LCM_METRIC("testsrc.1080p30_interval_p50", Percentile(iv, 0.5), "ms");
    LCM_METRIC("testsrc.1080p30_interval_p95", Percentile(iv, 0.95), "ms");
    LCM_METRIC("testsrc.1080p30_jitter_p95", Percentile(jitter, 0.95), "ms");
    LCM_CHECK_MSG(n >= 87 && n <= 93, "frames=%zu", n);
    LCM_CHECK(n == after_stop); // no callback after stop
    LCM_CHECK(ctx.bad_flags == 0);
    for (size_t k = 1; k < n; ++k) LCM_CHECK(ctx.seqs[k] == ctx.seqs[k - 1] + 1);
}

LCM_TEST("testsrc.pacing_4k30_and_render_time") {
    lcm_testsrc* s = MakeSrc(3840, 2160, 2);
    LCM_CHECK(s);
    std::vector<double> ms;
    for (int k = 0; k < 40; ++k) {
        const int64_t t0 = lcm_clock_now_100ns();
        lcm_frame* f = nullptr;
        LCM_CHECK_HR(lcm_testsrc_render(s, k, &f));
        ms.push_back((lcm_clock_now_100ns() - t0) / 10000.0);
        lcm_frame_release(f);
    }
    ms.erase(ms.begin(), ms.begin() + 5); // warm-up
    LCM_METRIC("testsrc.render_4k_p50", Percentile(ms, 0.5), "ms");
    LCM_METRIC("testsrc.render_4k_p95", Percentile(ms, 0.95), "ms");
    lcm_testsrc_close(s);
    LCM_CHECK_MSG(Percentile(ms, 0.95) < 33.3, "4K render does not fit a 30 fps frame period: %.2f ms", Percentile(ms, 0.95));

    PaceCtx ctx;
    s = MakeSrc(3840, 2160, 3, 30, OnPaceFrame, &ctx);
    LCM_CHECK(s);
    LCM_CHECK_HR(lcm_testsrc_start(s));
    Sleep(2000);
    lcm_testsrc_close(s);
    LCM_METRIC("testsrc.4k30_frames_in_2s", ctx.arrivals.size(), "frames");
    LCM_CHECK_MSG(ctx.arrivals.size() >= 57 && ctx.arrivals.size() <= 63, "frames=%zu", ctx.arrivals.size());
}

namespace {
void LCM_CALL OnSlowFrame(void* u, lcm_frame* f) {
    auto* c = static_cast<PaceCtx*>(u);
    lcm_frame_info i{};
    lcm_frame_get_info(f, &i);
    {
        std::lock_guard<std::mutex> l(c->m);
        c->arrivals.push_back(i.capture_100ns);
    }
    Sleep(70); // consumer slower than 30 fps
}
} // namespace

LCM_TEST("testsrc.skips_when_late_instead_of_bursting") {
    PaceCtx ctx;
    lcm_testsrc* s = MakeSrc(640, 360, 4, 30, OnSlowFrame, &ctx);
    LCM_CHECK(s);
    LCM_CHECK_HR(lcm_testsrc_start(s));
    Sleep(1500);
    lcm_testsrc_close(s);
    // With a 70 ms consumer, ~14 fps are possible; no two frames may be generated back-to-back (< 20 ms apart).
    int bursts = 0;
    for (size_t k = 1; k < ctx.arrivals.size(); ++k)
        if (ctx.arrivals[k] - ctx.arrivals[k - 1] < 200000) ++bursts;
    LCM_METRIC("testsrc.slow_consumer_frames_1500ms", ctx.arrivals.size(), "frames");
    LCM_CHECK_MSG(bursts == 0, "%d bursts", bursts);
    LCM_CHECK(ctx.arrivals.size() >= 15 && ctx.arrivals.size() <= 23);
}

LCM_TEST("testsrc.invalid_config_rejected") {
    lcm_testsrc_config cfg{};
    cfg.width = 1921;
    cfg.height = 1080;
    cfg.fps_num = 30;
    cfg.fps_den = 1;
    lcm_testsrc* s = nullptr;
    LCM_CHECK(FAILED(lcm_testsrc_create(&cfg, nullptr, nullptr, &s)) && !s);
    cfg.width = 1920;
    cfg.fps_den = 0;
    LCM_CHECK(FAILED(lcm_testsrc_create(&cfg, nullptr, nullptr, &s)) && !s);
}

LCM_TEST("testsrc.dump_bmp_when_requested") {
    // Visual check aid: set LCM_TEST_DUMP_DIR to write testsrc_1080p.bmp there.
    wchar_t dir[MAX_PATH];
    if (!GetEnvironmentVariableW(L"LCM_TEST_DUMP_DIR", dir, MAX_PATH)) return;
    lcm_testsrc* s = MakeSrc(1920, 1080, 0xC0DE);
    LCM_CHECK(s);
    lcm_frame* f = nullptr;
    LCM_CHECK_HR(lcm_testsrc_render(s, 1234, &f));
    lcm_testsrc_close(s);
    const int w = 1920, h = 1080;
    std::vector<uint8_t> bgra(static_cast<size_t>(w) * h * 4);
    LCM_CHECK_HR(lcm_frame_to_bgra(f, bgra.data(), w * 4, w, h));
    lcm_frame_release(f);
    const std::wstring path = std::wstring(dir) + L"\\testsrc_1080p.bmp";
    FILE* fp = nullptr;
    LCM_CHECK(_wfopen_s(&fp, path.c_str(), L"wb") == 0 && fp);
    BITMAPFILEHEADER fh{};
    BITMAPINFOHEADER ih{};
    ih.biSize = sizeof(ih);
    ih.biWidth = w;
    ih.biHeight = -h;
    ih.biPlanes = 1;
    ih.biBitCount = 32;
    fh.bfType = 0x4D42;
    fh.bfOffBits = sizeof(fh) + sizeof(ih);
    fh.bfSize = static_cast<DWORD>(fh.bfOffBits + bgra.size());
    fwrite(&fh, sizeof(fh), 1, fp);
    fwrite(&ih, sizeof(ih), 1, fp);
    fwrite(bgra.data(), 1, bgra.size(), fp);
    fclose(fp);
}
