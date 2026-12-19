// Scaler tests (GPU video processor vs CPU). Copyright (c) 2026 KotorinChunChun. MIT License.
#include "test_framework.h"
#include "lancamera_media.h"
#include <algorithm>
#include <cmath>
#include <cstring>
#include <vector>

namespace {

lcm_frame_info Info(const lcm_frame* f) {
    lcm_frame_info i{};
    lcm_frame_get_info(f, &i);
    return i;
}

double MeanY(const lcm_frame* f, int x0, int y0, int x1, int y1) {
    const lcm_frame_info i = Info(f);
    double s = 0;
    for (int y = y0; y < y1; ++y)
        for (int x = x0; x < x1; ++x) s += i.y[static_cast<size_t>(y) * i.stride + x];
    return s / (static_cast<double>(x1 - x0) * (y1 - y0));
}

double MeanAbsDiffY(const lcm_frame* a, const lcm_frame* b) {
    const lcm_frame_info i = Info(a), j = Info(b);
    double s = 0;
    for (int y = 0; y < i.height; ++y)
        for (int x = 0; x < i.width; ++x) s += std::abs(i.y[static_cast<size_t>(y) * i.stride + x] - j.y[static_cast<size_t>(y) * j.stride + x]);
    return s / (static_cast<double>(i.width) * i.height);
}

lcm_frame* Render4k() {
    lcm_testsrc_config cfg{};
    cfg.width = 3840;
    cfg.height = 2160;
    cfg.fps_num = 30;
    cfg.fps_den = 1;
    cfg.source_tag = 9;
    lcm_testsrc* s = nullptr;
    if (FAILED(lcm_testsrc_create(&cfg, nullptr, nullptr, &s))) return nullptr;
    lcm_frame* f = nullptr;
    lcm_testsrc_render(s, 5, &f);
    lcm_testsrc_close(s);
    return f;
}

// Left half Y=235, right half Y=16; top half U=V=128, bottom half U=200.
lcm_frame* HalfFrame(int w, int h) {
    lcm_frame* f = nullptr;
    if (FAILED(lcm_frame_alloc(w, h, &f))) return nullptr;
    const lcm_frame_info i = Info(f);
    for (int y = 0; y < h; ++y) std::memset(i.y + static_cast<size_t>(y) * i.stride, 235, w / 2);
    return f;
}

} // namespace

LCM_TEST("scaler.gpu_available_on_hardware_adapter") {
    lcm_scaler* sc = nullptr;
    LCM_CHECK_HR(lcm_scaler_create(0, &sc));
    const int gpu = lcm_scaler_is_gpu(sc);
    wchar_t err[256];
    lcm_last_error_message(err, 256);
    lcm_scaler_close(sc);
    char narrow[512];
    WideCharToMultiByte(CP_UTF8, 0, err, -1, narrow, sizeof(narrow), nullptr, nullptr);
    LCM_CHECK_MSG(gpu == 1, "D3D11 video processor not active: %s", narrow);
    LCM_CHECK_HR(lcm_scaler_create(LCM_SCALER_FLAG_FORCE_CPU, &sc));
    LCM_CHECK(lcm_scaler_is_gpu(sc) == 0);
    lcm_scaler_close(sc);
}

LCM_TEST("scaler.4k_to_1080p_gpu_vs_cpu") {
    lcm_frame* src = Render4k();
    LCM_CHECK(src);
    lcm_scaler* gpu = nullptr;
    lcm_scaler* cpu = nullptr;
    LCM_CHECK_HR(lcm_scaler_create(0, &gpu));
    LCM_CHECK_HR(lcm_scaler_create(LCM_SCALER_FLAG_FORCE_CPU, &cpu));
    double t[2] = {0, 0}, cpu_ms[2] = {0, 0};
    lcm_frame* out[2] = {nullptr, nullptr};
    lcm_scaler* scs[2] = {gpu, cpu};
    for (int k = 0; k < 2; ++k) {
        lcm_frame* warm = nullptr;
        LCM_CHECK_HR(lcm_scaler_process(scs[k], src, nullptr, 1920, 1080, &warm));
        lcm_frame_release(warm);
        const int runs = 20;
        FILETIME c0, e0, k0, u0, k1, u1;
        GetThreadTimes(GetCurrentThread(), &c0, &e0, &k0, &u0);
        const int64_t t0 = lcm_clock_now_100ns();
        for (int r = 0; r < runs; ++r) {
            lcm_frame* o = nullptr;
            LCM_CHECK_HR(lcm_scaler_process(scs[k], src, nullptr, 1920, 1080, &o));
            if (out[k]) lcm_frame_release(out[k]);
            out[k] = o;
        }
        t[k] = (lcm_clock_now_100ns() - t0) / 10000.0 / runs;
        GetThreadTimes(GetCurrentThread(), &c0, &e0, &k1, &u1);
        auto ft = [](FILETIME f) { return static_cast<double>(static_cast<uint64_t>(f.dwHighDateTime) << 32 | f.dwLowDateTime); };
        cpu_ms[k] = (ft(k1) - ft(k0) + ft(u1) - ft(u0)) / 10000.0 / runs;
    }
    LCM_METRIC("scaler.4k_to_1080p_gpu_thread_cpu", cpu_ms[0], "ms");
    LCM_METRIC("scaler.4k_to_1080p_cpu_thread_cpu", cpu_ms[1], "ms");
    LCM_METRIC("scaler.4k_to_1080p_gpu", t[0], "ms");
    LCM_METRIC("scaler.4k_to_1080p_cpu", t[1], "ms");
    const double mean_gpu = MeanY(out[0], 0, 0, 1920, 1080), mean_cpu = MeanY(out[1], 0, 0, 1920, 1080);
    const double mad = MeanAbsDiffY(out[0], out[1]);
    LCM_METRIC("scaler.gpu_cpu_mean_luma_diff", std::fabs(mean_gpu - mean_cpu), "levels");
    LCM_METRIC("scaler.gpu_cpu_mean_abs_diff", mad, "levels");
    // 4K -> 720p as well (alternative send size).
    lcm_frame* o720 = nullptr;
    int64_t t0 = lcm_clock_now_100ns();
    LCM_CHECK_HR(lcm_scaler_process(gpu, src, nullptr, 1280, 720, &o720));
    LCM_METRIC("scaler.4k_to_720p_gpu_incl_setup", (lcm_clock_now_100ns() - t0) / 10000.0, "ms");
    lcm_frame_release(o720);
    t0 = lcm_clock_now_100ns();
    LCM_CHECK_HR(lcm_scaler_process(gpu, src, nullptr, 1280, 720, &o720));
    LCM_METRIC("scaler.4k_to_720p_gpu", (lcm_clock_now_100ns() - t0) / 10000.0, "ms");
    lcm_frame_release(o720);
    // Equal-size 1080p crop of the 4K centre (1:1 cut-out) vs full downscale.
    const lcm_rect_f centre{0.25f, 0.25f, 0.5f, 0.5f};
    lcm_frame* cut = nullptr;
    LCM_CHECK_HR(lcm_scaler_process(gpu, src, &centre, 1920, 1080, &cut));
    t0 = lcm_clock_now_100ns();
    lcm_frame_release(cut);
    LCM_CHECK_HR(lcm_scaler_process(gpu, src, &centre, 1920, 1080, &cut));
    LCM_METRIC("scaler.4k_centre_crop_1080p_gpu", (lcm_clock_now_100ns() - t0) / 10000.0, "ms");
    lcm_frame_release(cut);
    lcm_frame_release(out[0]);
    lcm_frame_release(out[1]);
    lcm_scaler_close(gpu);
    lcm_scaler_close(cpu);
    lcm_frame_release(src);
    LCM_CHECK_MSG(std::fabs(mean_gpu - mean_cpu) < 2.0, "mean luma gpu %.2f cpu %.2f", mean_gpu, mean_cpu);
    LCM_CHECK_MSG(mad < 6.0, "mean abs diff %.2f", mad);
}

LCM_TEST("scaler.crop_selects_region") {
    for (uint32_t flags : {0u, static_cast<uint32_t>(LCM_SCALER_FLAG_FORCE_CPU)}) {
        lcm_scaler* sc = nullptr;
        LCM_CHECK_HR(lcm_scaler_create(flags, &sc));
        lcm_frame* src = HalfFrame(1920, 1080);
        LCM_CHECK(src);
        const lcm_rect_f left{0.0f, 0.0f, 0.5f, 1.0f}, right{0.5f, 0.0f, 0.5f, 1.0f};
        lcm_frame* a = nullptr;
        lcm_frame* b = nullptr;
        lcm_frame* full = nullptr;
        LCM_CHECK_HR(lcm_scaler_process(sc, src, &left, 640, 360, &a));
        LCM_CHECK_HR(lcm_scaler_process(sc, src, &right, 640, 360, &b));
        LCM_CHECK_HR(lcm_scaler_process(sc, src, nullptr, 640, 360, &full));
        const double ma = MeanY(a, 8, 8, 632, 352), mb = MeanY(b, 8, 8, 632, 352);
        const double fl = MeanY(full, 0, 0, 300, 360), fr = MeanY(full, 340, 0, 640, 360);
        lcm_frame_release(a);
        lcm_frame_release(b);
        lcm_frame_release(full);
        lcm_frame_release(src);
        const int gpu = lcm_scaler_is_gpu(sc);
        lcm_scaler_close(sc);
        LCM_CHECK_MSG(ma > 225 && mb < 26, "gpu=%d left %.1f right %.1f", gpu, ma, mb);
        LCM_CHECK_MSG(fl > 225 && fr < 26, "gpu=%d full left %.1f right %.1f", gpu, fl, fr);
    }
}

LCM_TEST("scaler.keeps_metadata_and_sticky_flags") {
    for (uint32_t flags : {0u, static_cast<uint32_t>(LCM_SCALER_FLAG_FORCE_CPU)}) {
        lcm_scaler* sc = nullptr;
        LCM_CHECK_HR(lcm_scaler_create(flags, &sc));
        lcm_frame* src = nullptr;
        LCM_CHECK_HR(lcm_frame_alloc(1280, 720, &src));
        const uint32_t fl = LCM_FRAME_FLAG_DECODED | LCM_FRAME_FLAG_COMPOSITED | LCM_FRAME_FLAG_TEST_PATTERN | LCM_FRAME_FLAG_UPSCALED_SOURCE;
        LCM_CHECK_HR(lcm_frame_set_meta(src, 123456789, 42, 0x77, fl));
        for (auto sz : {std::pair{640, 360}, std::pair{1280, 720}, std::pair{1920, 1080}}) {
            lcm_frame* o = nullptr;
            LCM_CHECK_HR(lcm_scaler_process(sc, src, nullptr, sz.first, sz.second, &o));
            const lcm_frame_info i = Info(o);
            lcm_frame_release(o);
            LCM_CHECK(i.width == sz.first && i.height == sz.second);
            LCM_CHECK(i.capture_100ns == 123456789 && i.sequence == 42 && i.origin_id == 0x77 && i.flags == fl);
        }
        lcm_frame_release(src);
        lcm_scaler_close(sc);
    }
}

LCM_TEST("scaler.rejects_invalid_sizes") {
    lcm_scaler* sc = nullptr;
    LCM_CHECK_HR(lcm_scaler_create(0, &sc));
    lcm_frame* src = nullptr;
    LCM_CHECK_HR(lcm_frame_alloc(64, 64, &src));
    lcm_frame* o = nullptr;
    LCM_CHECK(FAILED(lcm_scaler_process(sc, src, nullptr, 641, 360, &o)) && !o);
    LCM_CHECK(FAILED(lcm_scaler_process(sc, src, nullptr, 0, 0, &o)) && !o);
    lcm_frame_release(src);
    lcm_scaler_close(sc);
}

LCM_TEST("scaler.alternating_sizes_reuse_pipelines") {
    lcm_frame* src = Render4k();
    LCM_CHECK(src);
    lcm_scaler* sc = nullptr;
    LCM_CHECK_HR(lcm_scaler_create(0, &sc));
    const int sizes[3][2] = {{1920, 1080}, {640, 360}, {1280, 720}};
    for (auto& sz : sizes) { // warm up every pipeline once
        lcm_frame* o = nullptr;
        LCM_CHECK_HR(lcm_scaler_process(sc, src, nullptr, sz[0], sz[1], &o));
        lcm_frame_release(o);
    }
    const int64_t t0 = lcm_clock_now_100ns();
    for (int k = 0; k < 30; ++k) {
        lcm_frame* o = nullptr;
        LCM_CHECK_HR(lcm_scaler_process(sc, src, nullptr, sizes[k % 3][0], sizes[k % 3][1], &o));
        lcm_frame_info i = Info(o);
        lcm_frame_release(o);
        LCM_CHECK(i.width == sizes[k % 3][0] && i.height == sizes[k % 3][1]);
    }
    const double avg = (lcm_clock_now_100ns() - t0) / 10000.0 / 30;
    LCM_METRIC("scaler.4k_alternating_3_sizes_avg", avg, "ms");
    lcm_scaler_close(sc);
    lcm_frame_release(src);
    LCM_CHECK_MSG(avg < 40.0, "avg %.2f ms", avg);
}
