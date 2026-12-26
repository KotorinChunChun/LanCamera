// Capture device classification, enumeration and camera capture tests.
// Copyright (c) 2026 KotorinChunChun. MIT License.
#include "test_framework.h"
#include "lancamera_media.h"
#include "../../src/LanCamera.Media/src/cap_device_classify.h"
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

using lcm::cap::ClassifyDevice;
using lcm::cap::HardwareKeyFromSymlink;
using lcm::cap::PickBestFormat;

namespace {

std::string Fourcc(uint32_t f) {
    std::string s;
    for (int i = 0; i < 4; ++i) {
        const char c = static_cast<char>((f >> (8 * i)) & 0xFF);
        s += (c >= 32 && c < 127) ? c : '?';
    }
    return s;
}

std::string Narrow(const wchar_t* w) {
    char buf[1024];
    WideCharToMultiByte(CP_UTF8, 0, w, -1, buf, sizeof(buf), nullptr, nullptr);
    return buf;
}

const char* KindName(int k) {
    switch (k) {
    case LCM_DEVICE_KIND_PHYSICAL: return "PHYSICAL";
    case LCM_DEVICE_KIND_VIRTUAL: return "VIRTUAL";
    case LCM_DEVICE_KIND_LANCAMERA: return "LANCAMERA";
    case LCM_DEVICE_KIND_REDIRECTED: return "REDIRECTED";
    default: return "UNKNOWN";
    }
}

double Percentile(std::vector<double> v, double p) {
    if (v.empty()) return 0;
    std::sort(v.begin(), v.end());
    return v[std::min(v.size() - 1, static_cast<size_t>(p * (v.size() - 1) + 0.5))];
}

const wchar_t* kUsbLink = L"\\\\?\\usb#vid_1e4e&pid_0103&mi_00#6&261061c2&0&0000#{e5323777-f976-4f5b-9b55-b94699c46e44}\\global";

} // namespace

LCM_TEST("devices.classify_rules") {
    // Hardware buses.
    LCM_CHECK(ClassifyDevice(kUsbLink, L"USB2.0 Camera") == LCM_DEVICE_KIND_PHYSICAL);
    LCM_CHECK(ClassifyDevice(L"\\\\?\\USB#VID_046D&PID_085B&MI_00#7&1a2b3c&0&0000#{e5323777-f976-4f5b-9b55-b94699c46e44}\\GLOBAL", L"Logitech BRIO") ==
              LCM_DEVICE_KIND_PHYSICAL);
    LCM_CHECK(ClassifyDevice(L"\\\\?\\pci#ven_8086&dev_a75d&subsys_00000000&rev_00#3&11583659&0&a0#{e5323777-f976-4f5b-9b55-b94699c46e44}\\global",
                             L"Capture Card") == LCM_DEVICE_KIND_PHYSICAL);
    LCM_CHECK(ClassifyDevice(L"\\\\?\\usb#vid_6e30&pid_fef3&mi_00#8&1&0&0000#{e5323777-f976-4f5b-9b55-b94699c46e44}\\global", L"OBSBOT Tiny 4K Camera") ==
              LCM_DEVICE_KIND_PHYSICAL);
    // Software / Frame Server virtual cameras.
    LCM_CHECK(ClassifyDevice(L"\\\\?\\swd#vcamdevapi#{a1b2c3d4-0000-0000-0000-000000000001}#{e5323777-f976-4f5b-9b55-b94699c46e44}\\global", L"Some Cam") ==
              LCM_DEVICE_KIND_VIRTUAL);
    LCM_CHECK(ClassifyDevice(L"\\\\?\\swd#mmdevapi#obs#{e5323777-f976-4f5b-9b55-b94699c46e44}", L"OBS Virtual Camera") == LCM_DEVICE_KIND_VIRTUAL);
    LCM_CHECK(ClassifyDevice(kUsbLink, L"Virtual Webcam") == LCM_DEVICE_KIND_VIRTUAL); // name wins over bus
    // LanCamera's own camera: by name or by CLSID in the link (takes precedence over everything).
    LCM_CHECK(ClassifyDevice(L"\\\\?\\swd#vcamdevapi#{24b627ad-423e-4969-9527-7b82393c219f}#{e5323777-f976-4f5b-9b55-b94699c46e44}\\global", L"Camera") ==
              LCM_DEVICE_KIND_LANCAMERA);
    LCM_CHECK(ClassifyDevice(L"\\\\?\\swd#vcamdevapi#abc#{e5323777-f976-4f5b-9b55-b94699c46e44}", L"LanCamera") == LCM_DEVICE_KIND_LANCAMERA);
    LCM_CHECK(ClassifyDevice(kUsbLink, L"LanCamera") == LCM_DEVICE_KIND_LANCAMERA);
    // Remote desktop redirection.
    LCM_CHECK(ClassifyDevice(L"\\\\?\\root#camera#0000#{e5323777-f976-4f5b-9b55-b94699c46e44}\\global", L"Remote Desktop Camera") ==
              LCM_DEVICE_KIND_REDIRECTED);
    LCM_CHECK(ClassifyDevice(L"\\\\?\\root#image#0001#{e5323777-f976-4f5b-9b55-b94699c46e44}\\global", L"Integrated Camera") == LCM_DEVICE_KIND_REDIRECTED);
    LCM_CHECK(ClassifyDevice(L"\\\\?\\swd#rdcamera#1#{e5323777-f976-4f5b-9b55-b94699c46e44}", L"Integrated Camera (Redirected)") ==
              LCM_DEVICE_KIND_REDIRECTED);
    LCM_CHECK(ClassifyDevice(L"\\\\?\\tsusb#vid_1e4e&pid_0103#1#{e5323777-f976-4f5b-9b55-b94699c46e44}", L"USB2.0 Camera") == LCM_DEVICE_KIND_REDIRECTED);
    // Unknown shapes are never physical.
    LCM_CHECK(ClassifyDevice(L"\\\\?\\acpi#int3474#1#{e5323777-f976-4f5b-9b55-b94699c46e44}", L"Front Camera") == LCM_DEVICE_KIND_UNKNOWN);
    LCM_CHECK(ClassifyDevice(L"\\\\?\\usb#root_hub#1#{e5323777-f976-4f5b-9b55-b94699c46e44}", L"Cam") == LCM_DEVICE_KIND_UNKNOWN);
    LCM_CHECK(ClassifyDevice(L"", L"USB2.0 Camera") == LCM_DEVICE_KIND_UNKNOWN);
    LCM_CHECK(ClassifyDevice(nullptr, nullptr) == LCM_DEVICE_KIND_UNKNOWN);
    LCM_CHECK(ClassifyDevice(L"usb#vid_1e4e&pid_0103#1", L"No prefix") == LCM_DEVICE_KIND_UNKNOWN);
}

LCM_TEST("devices.hardware_key") {
    LCM_CHECK(HardwareKeyFromSymlink(kUsbLink) == L"usb#vid_1e4e&pid_0103&mi_00#6&261061c2&0&0000");
    LCM_CHECK(HardwareKeyFromSymlink(L"\\\\?\\USB#VID_1E4E&PID_0103#ABC") == L"usb#vid_1e4e&pid_0103#abc");
    LCM_CHECK(HardwareKeyFromSymlink(L"garbage").empty());
}

namespace {

lcm_format Fmt(int idx, const char* cc, int w, int h, int num, int den = 1) {
    return lcm_format{idx, LCM_FOURCC(cc[0], cc[1], cc[2], cc[3]), w, h, num, den};
}

lcm::cap::FormatChoice Choose(const std::vector<lcm_format>& v) { return lcm::cap::ChooseFormat(v.data(), static_cast<int>(v.size())); }

} // namespace

LCM_TEST("format_choice.uhd30_over_fhd30") {
    const auto c = Choose({Fmt(0, "MJPG", 1920, 1080, 30), Fmt(1, "MJPG", 3840, 2160, 30)});
    LCM_CHECK(c.pick == 1 && c.reason == LCM_FORMAT_REASON_UHD);
}

LCM_TEST("format_choice.uhd15_loses_to_fhd30_with_reason") {
    // 4K15 is deliberately not auto-selected over 1080p30; the reason records the 4K rate.
    const auto c = Choose({Fmt(0, "MJPG", 3840, 2160, 15), Fmt(1, "MJPG", 1920, 1080, 30)});
    LCM_CHECK(c.pick == 1);
    LCM_CHECK(c.reason == LCM_FORMAT_REASON_FHD_UHD_LOW_RATE);
    LCM_CHECK(std::fabs(c.uhd_best_fps - 15.0) < 1e-9);
    LCM_CHECK(std::fabs(c.fhd_best_fps - 30.0) < 1e-9);
}

LCM_TEST("format_choice.uhd15_only_keeps_real_rate") {
    const auto c = Choose({Fmt(0, "MJPG", 3840, 2160, 15), Fmt(1, "YUY2", 3840, 2160, 10)});
    LCM_CHECK(c.pick == 0 && c.reason == LCM_FORMAT_REASON_FALLBACK);
    LCM_CHECK(std::fabs(c.uhd_best_fps - 15.0) < 1e-9);
}

LCM_TEST("format_choice.uhd30_preferred_over_uhd60") {
    // 4K30 over 4K60: the output is 30 fps, 60 fps only costs USB bandwidth and decode time.
    const auto c = Choose({Fmt(0, "MJPG", 3840, 2160, 60), Fmt(1, "MJPG", 3840, 2160, 30), Fmt(2, "MJPG", 1920, 1080, 30)});
    LCM_CHECK(c.pick == 1 && c.reason == LCM_FORMAT_REASON_UHD);
    LCM_CHECK(std::fabs(c.uhd_best_fps - 60.0) < 1e-9);
    // 4K60 only still counts as 4K at full rate.
    const auto d = Choose({Fmt(0, "MJPG", 1920, 1080, 30), Fmt(1, "MJPG", 3840, 2160, 60)});
    LCM_CHECK(d.pick == 1 && d.reason == LCM_FORMAT_REASON_UHD);
}

LCM_TEST("format_choice.fhd30_over_720p60") {
    const auto c = Choose({Fmt(0, "MJPG", 1280, 720, 60), Fmt(1, "MJPG", 1920, 1080, 30)});
    LCM_CHECK(c.pick == 1 && c.reason == LCM_FORMAT_REASON_FHD_NO_UHD);
    LCM_CHECK(c.uhd_best_fps == 0);
}

LCM_TEST("format_choice.vga30_only") {
    // This PC's USB2.0 Camera: YUY2 up to 640x480@30.
    const auto c = Choose({Fmt(0, "YUY2", 640, 480, 30), Fmt(1, "YUY2", 320, 240, 30), Fmt(2, "YUY2", 640, 480, 15), Fmt(3, "YUY2", 160, 120, 30)});
    LCM_CHECK(c.pick == 0 && c.reason == LCM_FORMAT_REASON_FALLBACK);
    LCM_CHECK(c.uhd_best_fps == 0 && c.fhd_best_fps == 0);
}

LCM_TEST("format_choice.subtype_order_on_duplicates") {
    // Equal size and rate: NV12 < YUY2 < MJPG < other < H264 (SubtypeRank), independent of list order.
    auto c = Choose({Fmt(0, "H264", 3840, 2160, 30), Fmt(1, "MJPG", 3840, 2160, 30), Fmt(2, "YUY2", 3840, 2160, 30)});
    LCM_CHECK(c.pick == 2);
    c = Choose({Fmt(0, "MJPG", 1920, 1080, 30), Fmt(1, "H264", 1920, 1080, 30), Fmt(2, "NV12", 1920, 1080, 30), Fmt(3, "YUY2", 1920, 1080, 30)});
    LCM_CHECK(c.pick == 2);
    c = Choose({Fmt(0, "H264", 1920, 1080, 30), Fmt(1, "RGB3", 1920, 1080, 30)});
    LCM_CHECK(c.pick == 1);
    // Exact duplicates: the first one is kept.
    c = Choose({Fmt(0, "MJPG", 1920, 1080, 30), Fmt(1, "MJPG", 1920, 1080, 30)});
    LCM_CHECK(c.pick == 0);
    // Existing mixed case: 4K30 MJPG over 1080p60, 4K30 H264 and 4K15 YUY2.
    c = Choose({Fmt(0, "YUY2", 640, 480, 30), Fmt(1, "MJPG", 1920, 1080, 60), Fmt(2, "H264", 3840, 2160, 30), Fmt(3, "MJPG", 3840, 2160, 30),
                Fmt(4, "YUY2", 3840, 2160, 15)});
    LCM_CHECK(c.pick == 3 && c.reason == LCM_FORMAT_REASON_UHD);
}

LCM_TEST("format_choice.fractional_rates") {
    // 29.97 (30000/1001) and 30.0003 (10000000/333333) count as 30.
    auto c = Choose({Fmt(0, "MJPG", 3840, 2160, 30000, 1001), Fmt(1, "MJPG", 1920, 1080, 30)});
    LCM_CHECK(c.pick == 0 && c.reason == LCM_FORMAT_REASON_UHD);
    c = Choose({Fmt(0, "MJPG", 3840, 2160, 10000000, 333333), Fmt(1, "MJPG", 1920, 1080, 30)});
    LCM_CHECK(c.pick == 0 && c.reason == LCM_FORMAT_REASON_UHD);
    c = Choose({Fmt(0, "MJPG", 1920, 1080, 30000, 1001), Fmt(1, "MJPG", 1280, 720, 60)});
    LCM_CHECK(c.pick == 0 && c.reason == LCM_FORMAT_REASON_FHD_NO_UHD);
    // 29.97 and 30 at the same size are equal rates: the subtype decides.
    c = Choose({Fmt(0, "MJPG", 1920, 1080, 30), Fmt(1, "YUY2", 1920, 1080, 30000, 1001)});
    LCM_CHECK(c.pick == 1);
    // 25 fps is not full rate: 4K25 loses to 1080p30.
    c = Choose({Fmt(0, "MJPG", 3840, 2160, 25), Fmt(1, "MJPG", 1920, 1080, 30)});
    LCM_CHECK(c.pick == 1 && c.reason == LCM_FORMAT_REASON_FHD_UHD_LOW_RATE);
    LCM_CHECK(std::fabs(c.uhd_best_fps - 25.0) < 1e-9);
}

LCM_TEST("format_choice.fallback_order") {
    // Neither 4K30 nor 1080p30: full rate first, then area, then rate.
    auto c = Choose({Fmt(0, "MJPG", 1280, 720, 30), Fmt(1, "MJPG", 2560, 1440, 15), Fmt(2, "MJPG", 2560, 1440, 24), Fmt(3, "YUY2", 640, 480, 30)});
    LCM_CHECK(c.pick == 0 && c.reason == LCM_FORMAT_REASON_FALLBACK);
    c = Choose({Fmt(0, "MJPG", 2560, 1440, 15), Fmt(1, "MJPG", 2560, 1440, 24)});
    LCM_CHECK(c.pick == 1);
    // 4K15 next to 720p30: 720p30 (full rate first); the 4K rate is still reported.
    c = Choose({Fmt(0, "MJPG", 3840, 2160, 15), Fmt(1, "MJPG", 1280, 720, 30)});
    LCM_CHECK(c.pick == 1 && c.reason == LCM_FORMAT_REASON_FALLBACK && std::fabs(c.uhd_best_fps - 15.0) < 1e-9);
    // 1080p15 only next to 720p30: same rule.
    c = Choose({Fmt(0, "MJPG", 1920, 1080, 15), Fmt(1, "MJPG", 1280, 720, 30)});
    LCM_CHECK(c.pick == 1 && std::fabs(c.fhd_best_fps - 15.0) < 1e-9);
}

LCM_TEST("format_choice.empty_and_invalid") {
    LCM_CHECK(lcm::cap::ChooseFormat(nullptr, 0).pick == -1);
    LCM_CHECK(lcm::cap::ChooseFormat(nullptr, 0).reason == LCM_FORMAT_REASON_NONE);
    LCM_CHECK(Choose({}).pick == -1);
    LCM_CHECK(PickBestFormat(nullptr, 0) == -1);
    // Zero sizes and zero / missing rates are ignored.
    auto c = Choose({Fmt(0, "MJPG", 0, 0, 30), Fmt(1, "MJPG", 3840, 2160, 0, 0)});
    LCM_CHECK(c.pick == -1 && c.reason == LCM_FORMAT_REASON_NONE && c.uhd_best_fps == 0);
    c = Choose({Fmt(0, "MJPG", 3840, 2160, 30, 0), Fmt(1, "YUY2", 640, 480, 30)});
    LCM_CHECK(c.pick == 1);
}

LCM_TEST("devices.enumerate_no_crash") {
    int32_t n = 0;
    LCM_CHECK_HR(lcm_device_enumerate(nullptr, 0, &n));
    std::vector<lcm_device_info> list(static_cast<size_t>(n) + 4);
    int32_t n2 = 0;
    LCM_CHECK_HR(lcm_device_enumerate(list.data(), static_cast<int32_t>(list.size()), &n2));
    LCM_CHECK(n2 == n);
    for (int i = 0; i < n2; ++i) {
        std::printf("    device: %s kind=%s key=%s\n", Narrow(list[i].name).c_str(), KindName(list[i].kind), Narrow(list[i].hardware_key).c_str());
        LCM_CHECK(list[i].id[0] != 0);
    }
    lcm_format fmt[4];
    int32_t fc = 0;
    LCM_CHECK(FAILED(lcm_device_formats(L"\\\\?\\usb#vid_dead&pid_beef#0#{e5323777-f976-4f5b-9b55-b94699c46e44}\\global", fmt, 4, &fc)));
}

namespace {

struct CapCtx {
    std::atomic<int64_t> frames{0};
    std::atomic<bool> closed{false};
    std::atomic<int> after_close{0};
    std::atomic<int> bad{0};
    std::mutex m;
    std::vector<double> latency_ms;  // callback time - capture_100ns
    std::vector<int64_t> arrivals;
    std::vector<int> states;
    int w = 0, h = 0;
    uint32_t flags = 0;
};

void LCM_CALL OnCapFrame(void* u, lcm_frame* f) {
    auto* c = static_cast<CapCtx*>(u);
    const int64_t now = lcm_clock_now_100ns();
    if (c->closed) c->after_close++;
    lcm_frame_info i{};
    lcm_frame_get_info(f, &i);
    if (!(i.flags & LCM_FRAME_FLAG_PHYSICAL_CAPTURE) || (i.flags & LCM_FRAME_FLAG_TEST_PATTERN) || i.origin_id != 0x51) c->bad++;
    c->frames++;
    std::lock_guard<std::mutex> l(c->m);
    c->latency_ms.push_back((now - i.capture_100ns) / 10000.0);
    c->arrivals.push_back(now);
    c->w = i.width;
    c->h = i.height;
    c->flags = i.flags;
}

void LCM_CALL OnCapStatus(void* u, int32_t state, lcm_result hr) {
    auto* c = static_cast<CapCtx*>(u);
    if (GetEnvironmentVariableW(L"LCM_TEST_VERBOSE", nullptr, 0))
        std::printf("    [status %p] state=%d hr=0x%08X frames=%lld t=%.3f\n", u, state, static_cast<unsigned>(hr), static_cast<long long>(c->frames.load()),
                    lcm_clock_now_100ns() / 1e7);
    if (c->closed && state != LCM_CAPTURE_STATE_STOPPED) c->after_close++;
    std::lock_guard<std::mutex> l(c->m);
    c->states.push_back(state);
}

bool FindUsbCamera(lcm_device_info& out) {
    int32_t n = 0;
    std::vector<lcm_device_info> list(32);
    if (FAILED(lcm_device_enumerate(list.data(), 32, &n))) return false;
    for (int i = 0; i < std::min(n, 32); ++i)
        if (wcsstr(list[i].name, L"USB2.0 Camera")) {
            out = list[i];
            return true;
        }
    return false;
}

double ProcessCpuMs() {
    FILETIME c, e, k, u;
    GetProcessTimes(GetCurrentProcess(), &c, &e, &k, &u);
    auto v = [](FILETIME f) { return (static_cast<uint64_t>(f.dwHighDateTime) << 32 | f.dwLowDateTime) / 10000.0; };
    return v(k) + v(u);
}

// Opens the camera with the current LCM_CAPTURE_PATH and captures for `ms`.
bool RunCapture(const lcm_device_info& dev, int format_index, int ms, const char* tag, lcm_capture_stats& st, CapCtx& ctx) {
    lcm_capture_config cfg{};
    cfg.format_index = format_index;
    cfg.origin_id = 0x51;
    lcm_capture* cap = nullptr;
    const int64_t t_open = lcm_clock_now_100ns();
    if (FAILED(lcm_capture_open(dev.id, &cfg, OnCapFrame, OnCapStatus, &ctx, &cap))) return false;
    while (ctx.frames == 0 && lcm_clock_now_100ns() - t_open < 100'000'000) Sleep(5);
    const double first_ms = (lcm_clock_now_100ns() - t_open) / 10000.0;
    {
        std::lock_guard<std::mutex> l(ctx.m);
        ctx.latency_ms.clear();
        ctx.arrivals.clear();
    }
    const double cpu0 = ProcessCpuMs();
    Sleep(ms);
    const double cpu = ProcessCpuMs() - cpu0;
    lcm_capture_get_stats(cap, &st);
    const int64_t t_close = lcm_clock_now_100ns();
    lcm_capture_close(cap);
    const double close_ms = (lcm_clock_now_100ns() - t_close) / 10000.0;
    ctx.closed = true;
    Sleep(300);
    char name[128];
    snprintf(name, sizeof(name), "capture.%s.first_frame", tag);
    LCM_METRIC(name, first_ms, "ms");
    snprintf(name, sizeof(name), "capture.%s.close", tag);
    LCM_METRIC(name, close_ms, "ms");
    snprintf(name, sizeof(name), "capture.%s.measured_fps", tag);
    LCM_METRIC(name, st.measured_fps, "fps");
    snprintf(name, sizeof(name), "capture.%s.process_cpu", tag);
    LCM_METRIC(name, cpu / ms * 100.0, "% of one core");
    std::lock_guard<std::mutex> l(ctx.m);
    snprintf(name, sizeof(name), "capture.%s.sample_to_callback_p50", tag);
    LCM_METRIC(name, Percentile(ctx.latency_ms, 0.5), "ms");
    snprintf(name, sizeof(name), "capture.%s.sample_to_callback_p95", tag);
    LCM_METRIC(name, Percentile(ctx.latency_ms, 0.95), "ms");
    std::vector<double> iv;
    for (size_t k = 1; k < ctx.arrivals.size(); ++k) iv.push_back((ctx.arrivals[k] - ctx.arrivals[k - 1]) / 10000.0);
    snprintf(name, sizeof(name), "capture.%s.interval_p95", tag);
    LCM_METRIC(name, Percentile(iv, 0.95), "ms");
    return true;
}

} // namespace

LCM_TEST("capture.[camera] usb_camera_physical_formats_and_capture") {
    lcm_device_info dev{};
    LCM_CHECK_MSG(FindUsbCamera(dev), "USB2.0 Camera not found");
    LCM_CHECK_MSG(dev.kind == LCM_DEVICE_KIND_PHYSICAL, "kind=%s", KindName(dev.kind));
    LCM_CHECK(wcsstr(dev.hardware_key, L"usb#vid_1e4e&pid_0103") == dev.hardware_key);
    lcm_format fmts[256];
    int32_t n = 0;
    LCM_CHECK_HR(lcm_device_formats(dev.id, fmts, 256, &n));
    LCM_CHECK(n > 0);
    for (int i = 0; i < std::min(n, 256); ++i)
        std::printf("    format %2d: %s %dx%d @ %d/%d\n", fmts[i].index, Fourcc(fmts[i].subtype).c_str(), fmts[i].width, fmts[i].height, fmts[i].fps_num,
                    fmts[i].fps_den);
    const int best = PickBestFormat(fmts, std::min(n, 256));
    LCM_CHECK(best >= 0);
    std::printf("    best: index %d %s %dx%d @ %d/%d\n", fmts[best].index, Fourcc(fmts[best].subtype).c_str(), fmts[best].width, fmts[best].height,
                fmts[best].fps_num, fmts[best].fps_den);

    SetEnvironmentVariableW(L"LCM_CAPTURE_PATH", nullptr);
    CapCtx ctx;
    lcm_capture_stats st{};
    LCM_CHECK(RunCapture(dev, -1, 3000, "default", st, ctx));
    std::printf("    stats: state=%d subtype=%s %dx%d nominal %d/%d frames=%lld dropped=%lld hw_decode=%d restarts=%d\n", st.state,
                Fourcc(st.native_subtype).c_str(), st.width, st.height, st.fps_num, st.fps_den, static_cast<long long>(st.frames_delivered),
                static_cast<long long>(st.frames_dropped), st.hw_decode, st.restarts);
    LCM_METRIC("capture.default.frames_dropped", st.frames_dropped, "frames");
    LCM_CHECK(st.state == LCM_CAPTURE_STATE_RUNNING);
    LCM_CHECK(st.native_subtype == fmts[best].subtype && st.width == fmts[best].width && st.height == fmts[best].height);
    std::printf("    choice: reason=%d candidates=%d chosen=%dx%d uhd_best=%.2f fhd_best=%.2f\n", st.format_reason, st.format_count, st.chosen_width,
                st.chosen_height, st.uhd_best_fps, st.fhd_best_fps);
    LCM_CHECK(st.format_count == n && st.chosen_width == fmts[best].width && st.chosen_height == fmts[best].height);
    LCM_CHECK(st.format_reason == lcm::cap::ChooseFormat(fmts, std::min(n, 256)).reason);
    LCM_CHECK(ctx.w == st.width && ctx.h == st.height);
    LCM_CHECK_MSG(ctx.after_close == 0, "%d callbacks after close", ctx.after_close.load());
    LCM_CHECK(ctx.bad == 0);
    const double nominal = static_cast<double>(st.fps_num) / st.fps_den;
    LCM_CHECK_MSG(st.measured_fps > nominal * 0.8, "measured %.2f nominal %.2f", st.measured_fps, nominal);
    {
        std::lock_guard<std::mutex> l(ctx.m);
        LCM_CHECK(!ctx.states.empty() && ctx.states.front() == LCM_CAPTURE_STATE_STARTING && ctx.states.back() == LCM_CAPTURE_STATE_STOPPED);
        LCM_CHECK(std::find(ctx.states.begin(), ctx.states.end(), LCM_CAPTURE_STATE_RUNNING) != ctx.states.end());
    }
    LCM_CHECK(!(ctx.flags & LCM_FRAME_FLAG_UPSCALED_SOURCE));
}

LCM_TEST("capture.[camera] conversion_path_comparison") {
    lcm_device_info dev{};
    LCM_CHECK(FindUsbCamera(dev));
    for (const wchar_t* path : {L"cpu", L"d3d", L"cpu", L"d3d"}) {
        SetEnvironmentVariableW(L"LCM_CAPTURE_PATH", path);
        CapCtx ctx;
        lcm_capture_stats st{};
        const std::string tag = Narrow(path);
        LCM_CHECK(RunCapture(dev, -1, 2000, tag.c_str(), st, ctx));
        std::printf("    path=%s hw_decode=%d fps=%.2f frames=%lld dropped=%lld\n", tag.c_str(), st.hw_decode, st.measured_fps,
                    static_cast<long long>(st.frames_delivered), static_cast<long long>(st.frames_dropped));
        LCM_CHECK(st.frames_delivered > 30 && ctx.after_close == 0);
    }
    SetEnvironmentVariableW(L"LCM_CAPTURE_PATH", nullptr);
}

LCM_TEST("capture.[camera] every_format_opens") {
    lcm_device_info dev{};
    LCM_CHECK(FindUsbCamera(dev));
    lcm_format fmts[256];
    int32_t n = 0;
    LCM_CHECK_HR(lcm_device_formats(dev.id, fmts, 256, &n));
    n = std::min(n, 256);
    // Every size and subtype first, its other frame rates after that; all camera tests together stay within a minute.
    std::vector<int> order, rest;
    for (int i = 0; i < n; ++i) {
        const bool seen = std::any_of(order.begin(), order.end(), [&](int k) {
            return fmts[k].subtype == fmts[i].subtype && fmts[k].width == fmts[i].width && fmts[k].height == fmts[i].height; });
        (seen ? rest : order).push_back(i);
    }
    order.insert(order.end(), rest.begin(), rest.end());
    const int64_t began = lcm_clock_now_100ns();
    int opened = 0;
    for (const int i : order) {
        if (lcm_clock_now_100ns() - began > 200'000'000) break;
        ++opened;
        CapCtx ctx;
        lcm_capture_config cfg{};
        cfg.format_index = fmts[i].index;
        cfg.origin_id = 0x51;
        lcm_capture* cap = nullptr;
        LCM_CHECK_HR(lcm_capture_open(dev.id, &cfg, OnCapFrame, OnCapStatus, &ctx, &cap));
        const int64_t t0 = lcm_clock_now_100ns();
        while (ctx.frames < 5 && lcm_clock_now_100ns() - t0 < 60'000'000) Sleep(5);
        lcm_capture_stats st{};
        lcm_capture_get_stats(cap, &st);
        lcm_capture_close(cap);
        std::printf("    format %2d %s %dx%d@%d/%d -> frames=%lld delivered %dx%d subtype %s first5 %.0f ms\n", fmts[i].index, Fourcc(fmts[i].subtype).c_str(),
                    fmts[i].width, fmts[i].height, fmts[i].fps_num, fmts[i].fps_den, static_cast<long long>(ctx.frames.load()), ctx.w, ctx.h,
                    Fourcc(st.native_subtype).c_str(), (lcm_clock_now_100ns() - t0) / 10000.0);
        LCM_CHECK_MSG(ctx.frames >= 5, "format %d delivered no frames", fmts[i].index);
        LCM_CHECK(ctx.w == fmts[i].width && ctx.h == fmts[i].height);
    }
    std::printf("    opened %d of %d formats\n", opened, n);
}

LCM_TEST("capture.missing_device_reports_removed_and_closes") {
    CapCtx ctx;
    lcm_capture_config cfg{};
    cfg.format_index = -1;
    lcm_capture* cap = nullptr;
    LCM_CHECK_HR(lcm_capture_open(L"\\\\?\\usb#vid_dead&pid_beef&mi_00#0&0&0&0000#{e5323777-f976-4f5b-9b55-b94699c46e44}\\global", &cfg, OnCapFrame,
                                  OnCapStatus, &ctx, &cap));
    lcm_capture_stats st{};
    const int64_t t0 = lcm_clock_now_100ns();
    do {
        Sleep(20);
        lcm_capture_get_stats(cap, &st);
    } while (st.state != LCM_CAPTURE_STATE_REMOVED && lcm_clock_now_100ns() - t0 < 50'000'000);
    const int64_t c0 = lcm_clock_now_100ns();
    lcm_capture_close(cap);
    const double close_ms = (lcm_clock_now_100ns() - c0) / 10000.0;
    ctx.closed = true;
    LCM_METRIC("capture.close_while_waiting_for_device", close_ms, "ms");
    LCM_CHECK_MSG(st.state == LCM_CAPTURE_STATE_REMOVED, "state=%d", st.state);
    LCM_CHECK(ctx.frames == 0);
    LCM_CHECK(close_ms < 1000);
    std::lock_guard<std::mutex> l(ctx.m);
    LCM_CHECK(!ctx.states.empty() && ctx.states.back() == LCM_CAPTURE_STATE_STOPPED);
}

LCM_TEST("capture.invalid_arguments") {
    lcm_capture_config cfg{};
    lcm_capture* cap = nullptr;
    LCM_CHECK(FAILED(lcm_capture_open(L"", &cfg, nullptr, nullptr, nullptr, &cap)) && !cap);
    LCM_CHECK(FAILED(lcm_capture_open(L"x", nullptr, nullptr, nullptr, nullptr, &cap)) && !cap);
    lcm_capture_close(nullptr);
}

LCM_TEST("capture.[camera] second_open_same_device") {
    // Windows shares cameras through the Frame Server; a second open either shares the
    // stream or reports IN_USE / FAILED while retrying. Neither may disturb the first.
    lcm_device_info dev{};
    LCM_CHECK(FindUsbCamera(dev));
    CapCtx a, b;
    lcm_capture_config cfg{};
    cfg.format_index = -1;
    cfg.origin_id = 0x51;
    lcm_capture* ca = nullptr;
    lcm_capture* cb = nullptr;
    LCM_CHECK_HR(lcm_capture_open(dev.id, &cfg, OnCapFrame, OnCapStatus, &a, &ca));
    const int64_t t0 = lcm_clock_now_100ns();
    while (a.frames < 5 && lcm_clock_now_100ns() - t0 < 60'000'000) Sleep(10);
    LCM_CHECK_HR(lcm_capture_open(dev.id, &cfg, OnCapFrame, OnCapStatus, &b, &cb));
    Sleep(3000);
    lcm_capture_stats sa{}, sb{};
    lcm_capture_get_stats(ca, &sa);
    lcm_capture_get_stats(cb, &sb);
    const int64_t a_before = a.frames;
    lcm_capture_close(cb);
    b.closed = true;
    // The first capture may have been preempted by the second: it must recover by itself.
    const int64_t t1 = lcm_clock_now_100ns();
    while (a.frames - a_before < 20 && lcm_clock_now_100ns() - t1 < 80'000'000) Sleep(20);
    LCM_METRIC("capture.recover_after_other_closed", (lcm_clock_now_100ns() - t1) / 10000.0, "ms");
    const int64_t a_after = a.frames;
    lcm_capture_close(ca);
    a.closed = true;
    std::printf("    first: state=%d fps=%.2f; second: state=%d fps=%.2f frames=%lld restarts=%d\n", sa.state, sa.measured_fps, sb.state, sb.measured_fps,
                static_cast<long long>(b.frames.load()), sb.restarts);
    LCM_CHECK(sb.state == LCM_CAPTURE_STATE_RUNNING || sb.state == LCM_CAPTURE_STATE_IN_USE || sb.state == LCM_CAPTURE_STATE_FAILED ||
              sb.state == LCM_CAPTURE_STATE_STARTING);
    LCM_CHECK_MSG(a_after - a_before >= 20, "first capture stalled after closing the second (%lld frames)", static_cast<long long>(a_after - a_before));
    LCM_CHECK(a.after_close == 0 && b.after_close == 0);
}
