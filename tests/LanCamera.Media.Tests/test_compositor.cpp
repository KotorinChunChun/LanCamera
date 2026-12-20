// Compositor tests. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "test_framework.h"
#include "lancamera_media.h"
#include <psapi.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <thread>
#include <vector>

namespace {

// ---- helpers -------------------------------------------------------------

struct Yuv { int y, u, v; };
// BT.709 limited range values of pure colours (as produced by lcm_frame_from_bgra).
constexpr Yuv kRed{63, 102, 240};
constexpr Yuv kGreen{173, 42, 26};
constexpr Yuv kBlue{32, 240, 118};

lcm_frame* SolidFrame(int w, int h, Yuv c, int64_t capture = 0, int64_t seq = 0, uint32_t flags = LCM_FRAME_FLAG_TEST_PATTERN) {
    lcm_frame* f = nullptr;
    if (FAILED(lcm_frame_alloc(w, h, &f))) return nullptr;
    lcm_frame_info i{};
    lcm_frame_get_info(f, &i);
    for (int y = 0; y < h; ++y) std::memset(i.y + static_cast<size_t>(y) * i.stride, c.y, w);
    for (int y = 0; y < h / 2; ++y) {
        uint8_t* row = i.uv + static_cast<size_t>(y) * i.stride;
        for (int x = 0; x < w / 2; ++x) { row[x * 2] = static_cast<uint8_t>(c.u); row[x * 2 + 1] = static_cast<uint8_t>(c.v); }
    }
    lcm_frame_set_meta(f, capture, seq, 0, flags);
    return f;
}

// Frame whose luma is given per pixel by fn(x, y); chroma neutral.
template <class Fn>
lcm_frame* LumaFrame(int w, int h, Fn fn) {
    lcm_frame* f = nullptr;
    if (FAILED(lcm_frame_alloc(w, h, &f))) return nullptr;
    lcm_frame_info i{};
    lcm_frame_get_info(f, &i);
    for (int y = 0; y < h; ++y)
        for (int x = 0; x < w; ++x) i.y[static_cast<size_t>(y) * i.stride + x] = static_cast<uint8_t>(fn(x, y));
    lcm_frame_set_meta(f, 1, 1, 0, LCM_FRAME_FLAG_TEST_PATTERN);
    return f;
}

lcm_color_adjust NoAdjust() {
    lcm_color_adjust a{};
    a.contrast = 1;
    a.saturation = 1;
    a.gamma = 1;
    return a;
}

lcm_layer Layer(int slot, lcm_rect_f dest, lcm_rect_f src = {0, 0, 1, 1}) {
    lcm_layer l{};
    l.input_slot = slot;
    l.source = src;
    l.dest = dest;
    l.opacity = 1;
    l.adjust = NoAdjust();
    return l;
}

lcm_scene_desc Scene(std::initializer_list<lcm_layer> layers, uint32_t bg = 0xFF000000) {
    lcm_scene_desc s{};
    s.background_bgra = bg;
    for (const auto& l : layers) s.layers[s.layer_count++] = l;
    return s;
}

struct Out {
    lcm_frame* f = nullptr;
    lcm_frame_info i{};
    ~Out() { if (f) lcm_frame_release(f); }
    int Y(int x, int y) const { return i.y[static_cast<size_t>(y) * i.stride + x]; }
    int U(int x, int y) const { return i.uv[static_cast<size_t>(y / 2) * i.stride + (x / 2) * 2]; }
    int V(int x, int y) const { return i.uv[static_cast<size_t>(y / 2) * i.stride + (x / 2) * 2 + 1]; }
    double MeanY(int x0, int y0, int x1, int y1) const {
        double s = 0;
        for (int y = y0; y < y1; ++y) for (int x = x0; x < x1; ++x) s += Y(x, y);
        return s / (static_cast<double>(x1 - x0) * (y1 - y0));
    }
};

HRESULT Render(lcm_compositor* c, const lcm_scene_desc* a, const lcm_scene_desc* b, float mix, int w, int h, Out& o) {
    if (o.f) { lcm_frame_release(o.f); o.f = nullptr; }
    HRESULT hr = lcm_compositor_render_nv12(c, a, b, mix, w, h, &o.f);
    if (SUCCEEDED(hr)) lcm_frame_get_info(o.f, &o.i);
    return hr;
}

bool Near(int v, int ref, int tol) { return std::abs(v - ref) <= tol; }

// Every pixel in [x0,x1)x[y0,y1) has the given colour (luma and chroma).
bool RegionIs(const Out& o, int x0, int y0, int x1, int y1, Yuv c, int tol, int* bad_x = nullptr, int* bad_y = nullptr) {
    for (int y = y0; y < y1; ++y)
        for (int x = x0; x < x1; ++x)
            if (!Near(o.Y(x, y), c.y, tol) || !Near(o.U(x, y), c.u, tol) || !Near(o.V(x, y), c.v, tol)) {
                if (bad_x) *bad_x = x;
                if (bad_y) *bad_y = y;
                return false;
            }
    return true;
}

bool SamePlanes(const Out& a, const Out& b) {
    if (a.i.width != b.i.width || a.i.height != b.i.height) return false;
    for (int y = 0; y < a.i.height; ++y) {
        if (std::memcmp(a.i.y + static_cast<size_t>(y) * a.i.stride, b.i.y + static_cast<size_t>(y) * b.i.stride, a.i.width)) return false;
        if (y < a.i.height / 2 && std::memcmp(a.i.uv + static_cast<size_t>(y) * a.i.stride, b.i.uv + static_cast<size_t>(y) * b.i.stride, a.i.width)) return false;
    }
    return true;
}

// Creates a compositor, optionally forcing WARP via the documented environment switch.
struct Comp {
    lcm_compositor* c = nullptr;
    HRESULT hr = E_FAIL;
    explicit Comp(bool warp = false, const wchar_t* upload = nullptr) {
        if (warp) SetEnvironmentVariableW(L"LCM_COMPOSITOR_FORCE_WARP", L"1");
        if (upload) SetEnvironmentVariableW(L"LCM_COMPOSITOR_UPLOAD", upload);
        hr = lcm_compositor_create(0, &c);
        SetEnvironmentVariableW(L"LCM_COMPOSITOR_FORCE_WARP", nullptr);
        SetEnvironmentVariableW(L"LCM_COMPOSITOR_UPLOAD", nullptr);
    }
    ~Comp() { lcm_compositor_close(c); }
    Comp(const Comp&) = delete;
    Comp& operator=(const Comp&) = delete;
};

// Sets a slot and drops the caller's reference.
void SetInput(lcm_compositor* c, int slot, lcm_frame* f) {
    lcm_compositor_set_input(c, slot, f);
    if (f) lcm_frame_release(f);
}

int RefCount(lcm_frame* f) {
    // lcm::Frame starts with std::atomic<int32_t> refs (src/LanCamera.Media/src/common.h).
    return reinterpret_cast<std::atomic<int32_t>*>(f)->load();
}

constexpr lcm_rect_f kFull{0, 0, 1, 1};

// ---- 1. program / preview independence -----------------------------------

void IndependenceTest(bool warp) {
    Comp comp(warp);
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    SetInput(c, 0, SolidFrame(1920, 1080, kRed, 100, 1));
    SetInput(c, 1, SolidFrame(1280, 720, kGreen, 100, 1));
    SetInput(c, 2, SolidFrame(3840, 2160, kBlue, 100, 1));
    const lcm_scene_desc program = Scene({Layer(0, kFull)});
    lcm_scene_desc preview = Scene({Layer(1, {0, 0, 0.5f, 1}), Layer(2, {0.5f, 0, 0.5f, 1})});
    const int W = 1920, H = 1080;
    Out first, a, b;
    LCM_CHECK_HR(Render(c, &program, nullptr, 0, W, H, first));
    int bx = -1, by = -1;
    LCM_CHECK_MSG(RegionIs(first, 0, 0, W, H, kRed, 3, &bx, &by), "program not pure red at %d,%d", bx, by);
    std::vector<uint8_t> bgra(640 * 360 * 4);
    for (int iter = 0; iter < 12; ++iter) {
        LCM_CHECK_HR(Render(c, &preview, nullptr, 0, W, H, b));
        if (iter == 0) {
            LCM_CHECK_MSG(RegionIs(b, 0, 0, W / 2 - 1, H, kGreen, 3, &bx, &by), "preview left not green at %d,%d", bx, by);
            LCM_CHECK_MSG(RegionIs(b, W / 2 + 1, 0, W, H, kBlue, 3, &bx, &by), "preview right not blue at %d,%d", bx, by);
        }
        // Mutate everything that belongs to the preview only, then render the program again.
        switch (iter % 4) {
        case 0: preview.layers[0].adjust.saturation = 0; preview.layers[1].adjust.hue_degrees = 90; break;
        case 1: preview.layers[0].adjust.brightness = 0.5f; preview.layers[1].source = {0.25f, 0.25f, 0.5f, 0.5f}; break;
        case 2: SetInput(c, 1, SolidFrame(1280, 720, kBlue, 200, iter)); SetInput(c, 2, SolidFrame(3840, 2160, kGreen, 200, iter)); break;
        case 3: preview = Scene({Layer(2, kFull), Layer(1, {0.6f, 0.6f, 0.3f, 0.3f})}, 0xFF00FF00); break;
        }
        LCM_CHECK_HR(lcm_compositor_render_bgra(c, &preview, nullptr, 0, 640, 360, bgra.data(), 640 * 4));
        LCM_CHECK_HR(Render(c, &program, nullptr, 0, W, H, a));
        LCM_CHECK_MSG(SamePlanes(first, a), "program output changed after preview change (iter %d)", iter);
    }
    // The program image must never contain a green or blue pixel (full scan).
    LCM_CHECK_MSG(RegionIs(a, 0, 0, W, H, kRed, 3, &bx, &by), "program contaminated at %d,%d", bx, by);
}

} // namespace

LCM_TEST("compositor.program_preview_independent") { IndependenceTest(false); }
LCM_TEST("compositor.program_preview_independent_warp") { IndependenceTest(true); }

LCM_TEST("compositor.info_adapter") {
    Comp hw;
    LCM_CHECK_HR(hw.hr);
    lcm_compositor_info info{};
    LCM_CHECK_HR(lcm_compositor_get_info(hw.c, &info));
    std::printf("    adapter: %ls (hardware=%d)\n", info.adapter, info.is_hardware);
    LCM_CHECK(info.adapter[0] != 0);
    LCM_CHECK_MSG(!std::wcsstr(info.adapter, L"Remote Display"), "remote display adapter must not be selected");
    Comp warp(true);
    LCM_CHECK_HR(warp.hr);
    LCM_CHECK_HR(lcm_compositor_get_info(warp.c, &info));
    LCM_CHECK(info.is_hardware == 0);
}

// ---- 2. crop / dest ------------------------------------------------------

LCM_TEST("compositor.crop_and_dest") {
    Comp comp;
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    // Left half white, right half black.
    SetInput(c, 0, LumaFrame(1920, 1080, [](int x, int) { return x < 960 ? 235 : 16; }));
    const int W = 1280, H = 720;
    Out o;
    // Crop the left half -> everything white (the last column may blend with the edge).
    lcm_scene_desc s = Scene({Layer(0, kFull, {0, 0, 0.5f, 1})});
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    for (int y = 0; y < H; ++y) for (int x = 0; x < W - 1; ++x) LCM_CHECK_MSG(o.Y(x, y) >= 232, "left crop: Y(%d,%d)=%d", x, y, o.Y(x, y));
    // Crop the right half -> everything black.
    s = Scene({Layer(0, kFull, {0.5f, 0, 0.5f, 1})});
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    for (int y = 0; y < H; ++y) for (int x = 1; x < W; ++x) LCM_CHECK_MSG(o.Y(x, y) <= 19, "right crop: Y(%d,%d)=%d", x, y, o.Y(x, y));
    // Quadrant zoom (digital PTZ): source quadrants have different luma.
    SetInput(c, 1, LumaFrame(1920, 1080, [](int x, int y) { return (x < 960 ? 40 : 90) + (y < 540 ? 0 : 100); }));
    const int expect[4] = {40, 90, 140, 190};
    for (int q = 0; q < 4; ++q) {
        s = Scene({Layer(1, kFull, {(q & 1) * 0.5f, (q >> 1) * 0.5f, 0.5f, 0.5f})});
        LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
        LCM_CHECK_MSG(Near(static_cast<int>(o.MeanY(2, 2, W - 2, H - 2) + 0.5), expect[q], 1), "quadrant %d mean %.1f", q, o.MeanY(2, 2, W - 2, H - 2));
    }
    // Destination rectangle: white layer at {0.25, 0.5, 0.25, 0.25} on black -> pixels [320,640) x [360,540).
    SetInput(c, 2, SolidFrame(640, 360, {235, 128, 128}));
    s = Scene({Layer(2, {0.25f, 0.5f, 0.25f, 0.25f})});
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    LCM_CHECK_MSG(o.Y(320, 400) >= 232 && o.Y(319, 400) <= 19, "left edge: %d %d", o.Y(319, 400), o.Y(320, 400));
    LCM_CHECK_MSG(o.Y(639, 400) >= 232 && o.Y(640, 400) <= 19, "right edge: %d %d", o.Y(639, 400), o.Y(640, 400));
    LCM_CHECK_MSG(o.Y(400, 360) >= 232 && o.Y(400, 359) <= 19, "top edge: %d %d", o.Y(400, 359), o.Y(400, 360));
    LCM_CHECK_MSG(o.Y(400, 539) >= 232 && o.Y(400, 540) <= 19, "bottom edge: %d %d", o.Y(400, 539), o.Y(400, 540));
    LCM_CHECK(o.Y(10, 10) <= 19 && o.Y(1270, 710) <= 19);
    // Border flag draws a frame inside the destination rectangle only.
    SetInput(c, 3, SolidFrame(640, 360, {16, 128, 128}));
    lcm_layer bl = Layer(3, {0.25f, 0.5f, 0.25f, 0.25f});
    bl.flags = LCM_LAYER_FLAG_BORDER;
    s = Scene({bl}, 0xFF404040);
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    LCM_CHECK_MSG(o.Y(320, 450) > 180 && o.Y(480, 450) < 25 && o.Y(318, 450) < 80, "border: %d %d %d", o.Y(320, 450), o.Y(480, 450), o.Y(318, 450));
}

// ---- 2b. downscale quality -----------------------------------------------

LCM_TEST("compositor.downscale_no_aliasing") {
    Comp comp;
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    // 4K with 1-pixel alternating columns and rows (worst case for aliasing).
    SetInput(c, 0, LumaFrame(3840, 2160, [](int x, int y) { return ((x + y) & 1) ? 235 : 16; }));
    lcm_scene_desc s = Scene({Layer(0, kFull)});
    const int sizes[][2] = {{320, 180}, {640, 360}, {1000, 562}, {1920, 1080}, {1280, 720}};
    for (const auto& sz : sizes) {
        Out o;
        LCM_CHECK_HR(Render(c, &s, nullptr, 0, sz[0], sz[1], o));
        double sum = 0, sq = 0;
        int mn = 255, mx = 0;
        const int n = sz[0] * sz[1];
        for (int y = 0; y < sz[1]; ++y)
            for (int x = 0; x < sz[0]; ++x) { const int v = o.Y(x, y); sum += v; sq += static_cast<double>(v) * v; mn = std::min(mn, v); mx = std::max(mx, v); }
        const double mean = sum / n, sd = std::sqrt(std::max(0.0, sq / n - mean * mean));
        std::printf("    %dx%d: mean=%.1f sd=%.2f min=%d max=%d\n", sz[0], sz[1], mean, sd, mn, mx);
        LCM_CHECK_MSG(Near(static_cast<int>(mean + 0.5), 126, 4) && sd < 6.0, "aliasing at %dx%d: mean=%.1f sd=%.2f", sz[0], sz[1], mean, sd);
    }
}

// ---- 3. colour adjustment ------------------------------------------------

LCM_TEST("compositor.color_adjust") {
    Comp comp;
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    const int W = 640, H = 360;
    SetInput(c, 0, SolidFrame(640, 360, {126, 128, 128}));   // mid grey
    SetInput(c, 1, SolidFrame(640, 360, kRed));
    SetInput(c, 2, LumaFrame(640, 360, [](int x, int) { return x < 320 ? 80 : 170; }));
    Out base, o;
    auto with = [&](int slot, auto fn) {
        lcm_layer l = Layer(slot, kFull);
        fn(l.adjust);
        return Scene({l});
    };
    // brightness +0.2 -> luma +0.2*219 ~= 44
    lcm_scene_desc s = with(0, [](lcm_color_adjust&) {});
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, base));
    s = with(0, [](lcm_color_adjust& a) { a.brightness = 0.2f; });
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    const double dy = o.MeanY(0, 0, W, H) - base.MeanY(0, 0, W, H);
    LCM_CHECK_MSG(dy > 38 && dy < 50, "brightness delta %.1f", dy);
    // saturation 0 on red -> neutral chroma
    s = with(1, [](lcm_color_adjust& a) { a.saturation = 0; });
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    LCM_CHECK_MSG(Near(o.U(100, 100), 128, 2) && Near(o.V(100, 100), 128, 2), "sat0 UV=%d,%d", o.U(100, 100), o.V(100, 100));
    // saturation 2 -> stronger chroma (red is already at the gamut edge, so check V does not drop)
    // hue 180 on red -> cyan side: U > 128, V < 128
    s = with(1, [](lcm_color_adjust& a) { a.hue_degrees = 180; });
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    LCM_CHECK_MSG(o.U(100, 100) > 133 && o.V(100, 100) < 100, "hue180 UV=%d,%d", o.U(100, 100), o.V(100, 100));
    // contrast: difference between the two halves shrinks / grows
    auto spread = [&](float contrast) {
        lcm_scene_desc sc = with(2, [contrast](lcm_color_adjust& a) { a.contrast = contrast; });
        Render(c, &sc, nullptr, 0, W, H, o);
        return o.MeanY(330, 0, W, H) - o.MeanY(0, 0, 310, H);
    };
    const double s05 = spread(0.5f), s10 = spread(1.0f), s15 = spread(1.5f);
    LCM_CHECK_MSG(std::fabs(s05 - s10 * 0.5) < 3 && std::fabs(s15 - s10 * 1.5) < 3, "contrast spreads %.1f %.1f %.1f", s05, s10, s15);
    // gamma > 1 brightens mid tones, < 1 darkens
    s = with(0, [](lcm_color_adjust& a) { a.gamma = 2.0f; });
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    const double g2 = o.MeanY(0, 0, W, H);
    s = with(0, [](lcm_color_adjust& a) { a.gamma = 0.5f; });
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    const double g05 = o.MeanY(0, 0, W, H);
    const double g1 = base.MeanY(0, 0, W, H);
    LCM_CHECK_MSG(g2 > g1 + 30 && g05 < g1 - 30, "gamma %.1f %.1f %.1f", g05, g1, g2);
    // Adjustment applies to its own layer only.
    lcm_layer left = Layer(0, {0, 0, 0.5f, 1}), right = Layer(1, {0.5f, 0, 0.5f, 1});
    s = Scene({left, right});
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, base));
    right.adjust.brightness = 0.3f;
    right.adjust.saturation = 0.2f;
    s = Scene({left, right});
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    for (int y = 0; y < H; ++y)
        for (int x = 0; x < W / 2 - 2; ++x)
            LCM_CHECK_MSG(o.Y(x, y) == base.Y(x, y) && o.U(x, y) == base.U(x, y) && o.V(x, y) == base.V(x, y), "left layer changed at %d,%d", x, y);
    LCM_CHECK(o.Y(W - 10, 10) > base.Y(W - 10, 10) + 40);
}

LCM_TEST("compositor.keeps_outstanding_outputs_immutable") {
    Comp comp;
    LCM_CHECK_HR(comp.hr);
    auto s = Scene({Layer(0, kFull)});
    Out first, next;
    LCM_CHECK_HR(Render(comp.c, &s, nullptr, 0, 640, 360, first));
    LCM_CHECK_HR(Render(comp.c, &s, nullptr, 0, 640, 360, next));
    LCM_CHECK(next.f != first.f);
    const auto reused = next.f;
    LCM_CHECK_HR(Render(comp.c, &s, nullptr, 0, 640, 360, next));
    LCM_CHECK(next.f == reused);
    lcm_frame_info held{};
    LCM_CHECK_HR(lcm_frame_get_info(first.f, &held));
    LCM_CHECK(held.sequence == first.i.sequence && next.i.sequence > held.sequence);
    LCM_CHECK_HR(Render(comp.c, &s, nullptr, 0, 1280, 720, next));
    LCM_CHECK(next.i.width == 1280 && next.i.height == 720);
}

LCM_TEST("compositor.invalid_arguments") {
    Comp comp;
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    lcm_frame* f = nullptr;
    lcm_scene_desc s = Scene({Layer(0, kFull)});
    LCM_CHECK(lcm_compositor_render_nv12(c, &s, nullptr, 0.5f, 640, 360, &f) == E_INVALIDARG && !f); // b missing
    LCM_CHECK(lcm_compositor_render_nv12(c, &s, nullptr, 0, 641, 360, &f) == E_INVALIDARG);
    lcm_scene_desc bad = s;
    bad.layers[0].adjust = lcm_color_adjust{}; // gamma 0 is out of range
    LCM_CHECK(lcm_compositor_render_nv12(c, &bad, nullptr, 0, 640, 360, &f) == E_INVALIDARG);
    bad = s;
    bad.layers[0].input_slot = LCM_MAX_INPUT_SLOTS;
    LCM_CHECK(lcm_compositor_render_nv12(c, &bad, nullptr, 0, 640, 360, &f) == E_INVALIDARG);
    bad = s;
    bad.layers[0].source = {0.6f, 0, 0.6f, 1};
    LCM_CHECK(lcm_compositor_render_nv12(c, &bad, nullptr, 0, 640, 360, &f) == E_INVALIDARG);
    bad = s;
    bad.layer_count = LCM_MAX_LAYERS + 1;
    LCM_CHECK(lcm_compositor_render_nv12(c, &bad, nullptr, 0, 640, 360, &f) == E_INVALIDARG);
    LCM_CHECK(lcm_compositor_set_input(c, -1, nullptr) == E_INVALIDARG);
    LCM_CHECK(lcm_compositor_set_input(c, LCM_MAX_INPUT_SLOTS, nullptr) == E_INVALIDARG);
    std::vector<uint8_t> buf(640 * 360 * 4);
    LCM_CHECK(lcm_compositor_render_bgra(c, &s, nullptr, 0, 640, 360, buf.data(), 100) == E_INVALIDARG);
}

// ---- 4. missing slot ------------------------------------------------------

LCM_TEST("compositor.missing_slot_placeholder") {
    Comp comp;
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    const int W = 1280, H = 720;
    lcm_frame* red = SolidFrame(1920, 1080, kRed, 50, 1);
    LCM_CHECK_HR(lcm_compositor_set_input(c, 0, red));
    lcm_scene_desc s = Scene({Layer(0, kFull), Layer(5, {0.6f, 0.6f, 0.35f, 0.35f})});
    Out o;
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    LCM_CHECK(Near(o.V(100, 100), kRed.v, 3));
    LCM_CHECK_MSG((o.i.flags & LCM_FRAME_FLAG_PLACEHOLDER) != 0, "never-set slot 5 must be a placeholder");
    // Slot 0 disconnects: no red may remain anywhere.
    LCM_CHECK_HR(lcm_compositor_set_input(c, 0, nullptr));
    LCM_CHECK_MSG(RefCount(red) == 1, "compositor must drop the input reference (refs=%d)", RefCount(red));
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    int maxy = 0;
    double sumy = 0;
    for (int y = 0; y < H; ++y)
        for (int x = 0; x < W; ++x) {
            LCM_CHECK_MSG(Near(o.U(x, y), 128, 6) && Near(o.V(x, y), 128, 6), "stale colour at %d,%d UV=%d,%d", x, y, o.U(x, y), o.V(x, y));
            maxy = std::max(maxy, o.Y(x, y));
            sumy += o.Y(x, y);
        }
    const double meany = sumy / (W * H);
    LCM_CHECK_MSG(meany < 70 && maxy > meany + 80, "placeholder should be dark with bright text: mean=%.1f max=%d", meany, maxy);
    LCM_CHECK((o.i.flags & LCM_FRAME_FLAG_PLACEHOLDER) != 0 && (o.i.flags & LCM_FRAME_FLAG_COMPOSITED) != 0);
    // Reconnect -> live image again.
    LCM_CHECK_HR(lcm_compositor_set_input(c, 0, red));
    LCM_CHECK_HR(lcm_compositor_set_input(c, 5, red));
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, W, H, o));
    LCM_CHECK(Near(o.V(100, 100), kRed.v, 3) && (o.i.flags & LCM_FRAME_FLAG_PLACEHOLDER) == 0);
    lcm_frame_release(red);
}

// ---- 5. crossfade --------------------------------------------------------

namespace {
void CrossfadeTest(bool warp) {
    Comp comp(warp);
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    const int W = 640, H = 360;
    SetInput(c, 0, SolidFrame(1920, 1080, kRed));
    SetInput(c, 1, SolidFrame(1920, 1080, kGreen));
    const lcm_scene_desc a = Scene({Layer(0, kFull)}), b = Scene({Layer(1, kFull)});
    Out only_a, only_b, m0, m5, m1;
    LCM_CHECK_HR(Render(c, &a, nullptr, 0, W, H, only_a));
    LCM_CHECK_HR(Render(c, &b, nullptr, 0, W, H, only_b));
    LCM_CHECK_HR(Render(c, &a, &b, 0, W, H, m0));
    LCM_CHECK_HR(Render(c, &a, &b, 0.5f, W, H, m5));
    LCM_CHECK_HR(Render(c, &a, &b, 1, W, H, m1));
    LCM_CHECK(SamePlanes(only_a, m0));
    LCM_CHECK(SamePlanes(only_b, m1));
    // Gamma-space midpoint of (1,0,0) and (0,1,0) = (0.5,0.5,0): Y 117.6, U 72, V 133.
    int bx = -1, by = -1;
    LCM_CHECK_MSG(RegionIs(m5, 0, 0, W, H, {118, 72, 133}, 3, &bx, &by), "mix 0.5 at %d,%d: %d %d %d", bx, by, m5.Y(bx, by), m5.U(bx, by), m5.V(bx, by));
    // BGRA output of the same crossfade.
    std::vector<uint8_t> px(static_cast<size_t>(W) * H * 4);
    LCM_CHECK_HR(lcm_compositor_render_bgra(c, &a, &b, 0.5f, W, H, px.data(), W * 4));
    const uint8_t* p = &px[(static_cast<size_t>(100) * W + 100) * 4];
    LCM_CHECK_MSG(p[0] <= 3 && Near(p[1], 128, 3) && Near(p[2], 128, 3) && p[3] == 255, "bgra %d %d %d %d", p[0], p[1], p[2], p[3]);
}
} // namespace

LCM_TEST("compositor.crossfade") { CrossfadeTest(false); }
LCM_TEST("compositor.crossfade_warp") { CrossfadeTest(true); }

// ---- 6. metadata ---------------------------------------------------------

LCM_TEST("compositor.metadata") {
    Comp comp;
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    SetInput(c, 0, SolidFrame(640, 360, kRed, 1000, 1));
    SetInput(c, 1, SolidFrame(640, 360, kGreen, 500, 1, LCM_FRAME_FLAG_DECODED));
    SetInput(c, 2, SolidFrame(640, 360, kBlue, 200, 1));
    lcm_layer hidden = Layer(2, {0, 0, 0.1f, 0.1f});
    hidden.opacity = 0;
    lcm_layer l1 = Layer(1, {0.5f, 0, 0.5f, 1});
    const lcm_scene_desc s = Scene({Layer(0, {0, 0, 0.5f, 1}), l1, hidden});
    Out o;
    LCM_CHECK_HR(Render(c, &s, nullptr, 0, 640, 360, o));
    LCM_CHECK_MSG(o.i.capture_100ns == 500, "capture %lld", static_cast<long long>(o.i.capture_100ns));
    LCM_CHECK((o.i.flags & LCM_FRAME_FLAG_COMPOSITED) && (o.i.flags & LCM_FRAME_FLAG_DECODED));
    LCM_CHECK((o.i.flags & LCM_FRAME_FLAG_PLACEHOLDER) == 0);
    const int64_t seq1 = o.i.sequence;
    l1.opacity = 0;
    const lcm_scene_desc s2 = Scene({Layer(0, {0, 0, 0.5f, 1}), l1, hidden});
    LCM_CHECK_HR(Render(c, &s2, nullptr, 0, 640, 360, o));
    LCM_CHECK_MSG(o.i.capture_100ns == 1000, "capture %lld", static_cast<long long>(o.i.capture_100ns));
    LCM_CHECK((o.i.flags & LCM_FRAME_FLAG_DECODED) == 0 && o.i.sequence > seq1);
    // Crossfade: the oldest visible frame of both scenes.
    const lcm_scene_desc b = Scene({Layer(2, kFull)});
    LCM_CHECK_HR(Render(c, &s2, &b, 0.3f, 640, 360, o));
    LCM_CHECK(o.i.capture_100ns == 200);
    // No visible input -> now.
    const lcm_scene_desc empty = Scene({});
    const int64_t before = lcm_clock_now_100ns();
    LCM_CHECK_HR(Render(c, &empty, nullptr, 0, 640, 360, o));
    const int64_t after = lcm_clock_now_100ns();
    LCM_CHECK(o.i.capture_100ns >= before && o.i.capture_100ns <= after);
    LCM_CHECK(o.i.flags == LCM_FRAME_FLAG_COMPOSITED && o.i.width == 640 && o.i.height == 360);
    LCM_CHECK(Near(o.Y(5, 5), 16, 1)); // black background
}

// ---- 7. performance ------------------------------------------------------

namespace {
struct PerfResult { double median = 0, p95 = 0; };

PerfResult Percentiles(std::vector<double> v) {
    std::sort(v.begin(), v.end());
    PerfResult r;
    r.median = v[v.size() / 2];
    r.p95 = v[std::min(v.size() - 1, v.size() * 95 / 100)];
    return r;
}

// 1080p output, inputs 3x1080p + 1x4K, crossfade between a 2x2 grid and a picture-in-picture.
// fresh = every render sees a new frame on every slot (worst case: all cameras deliver).
void PerfRun(bool warp, const wchar_t* upload, int iterations, bool fresh, const char* tag) {
    Comp comp(warp, upload);
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    lcm_frame* frames[2][4] = {};
    for (int set = 0; set < 2; ++set)
        for (int i = 0; i < 4; ++i) {
            const int w = i == 3 ? 3840 : 1920, h = i == 3 ? 2160 : 1080;
            frames[set][i] = LumaFrame(w, h, [i, set](int x, int y) { return 16 + ((x / 8 + y / 8 + i * 30 + set * 7) % 200); });
        }
    lcm_layer adj = Layer(1, {0.5f, 0, 0.5f, 0.5f});
    adj.adjust.brightness = 0.1f;
    adj.adjust.hue_degrees = 10;
    adj.flags = LCM_LAYER_FLAG_BORDER;
    const lcm_scene_desc grid = Scene({Layer(0, {0, 0, 0.5f, 0.5f}), adj, Layer(2, {0, 0.5f, 0.5f, 0.5f}), Layer(3, {0.5f, 0.5f, 0.5f, 0.5f})});
    lcm_layer pip = Layer(0, {0.7f, 0.7f, 0.28f, 0.28f});
    pip.flags = LCM_LAYER_FLAG_BORDER;
    const lcm_scene_desc pipScene = Scene({Layer(3, kFull, {0.1f, 0.1f, 0.8f, 0.8f}), pip});
    std::vector<double> ms, total;
    for (int it = 0; it < iterations + 5; ++it) {
        if (fresh || it == 0)
            for (int i = 0; i < 4; ++i) {
                lcm_frame* f = frames[it & 1][i];
                lcm_frame_set_meta(f, lcm_clock_now_100ns(), it, 0, LCM_FRAME_FLAG_TEST_PATTERN);
                lcm_compositor_set_input(c, i, f);
            }
        else
            for (int i = 0; i < 4; ++i) lcm_compositor_set_input(c, i, frames[0][i]); // same frame again: must not re-upload
        lcm_frame* out = nullptr;
        const auto t0 = std::chrono::steady_clock::now();
        const HRESULT hr = lcm_compositor_render_nv12(c, &grid, &pipScene, 0.5f, 1920, 1080, &out);
        const auto t1 = std::chrono::steady_clock::now();
        LCM_CHECK_HR(hr);
        lcm_frame_release(out);
        lcm_compositor_info info{};
        lcm_compositor_get_info(c, &info);
        if (it >= 5) {
            ms.push_back(info.last_render_ms);
            total.push_back(std::chrono::duration<double, std::milli>(t1 - t0).count());
        }
    }
    for (int i = 0; i < 4; ++i) lcm_compositor_set_input(c, i, nullptr);
    for (auto& set : frames) for (auto* f : set) lcm_frame_release(f);
    const PerfResult r = Percentiles(ms), rt = Percentiles(total);
    char name[128];
    snprintf(name, sizeof(name), "compositor.%s.median_ms", tag);
    LCM_METRIC(name, r.median, "ms");
    snprintf(name, sizeof(name), "compositor.%s.p95_ms", tag);
    LCM_METRIC(name, r.p95, "ms");
    snprintf(name, sizeof(name), "compositor.%s.call_median_ms", tag);
    LCM_METRIC(name, rt.median, "ms");
}
} // namespace

LCM_TEST("compositor.perf_hw") {
    lcm_compositor_info info{};
    {
        Comp probe;
        LCM_CHECK_HR(probe.hr);
        lcm_compositor_get_info(probe.c, &info);
    }
    std::printf("    adapter: %ls (hardware=%d)\n", info.adapter, info.is_hardware);
    PerfRun(false, nullptr, 200, true, "hw_fresh");
    PerfRun(false, nullptr, 200, false, "hw_same_frames");
}

LCM_TEST("compositor.perf_upload_modes") {
    const wchar_t* modes[] = {L"update", L"dynamic", L"staging", L"planar"};
    const char* tags[] = {"upload_update", "upload_dynamic", "upload_staging", "upload_planar"};
    for (int i = 0; i < 4; ++i) PerfRun(false, modes[i], 200, true, tags[i]);
}

LCM_TEST("compositor.perf_warp") { PerfRun(true, nullptr, 20, true, "warp_fresh"); }
LCM_TEST("compositor.perf_warp_200 [slow]") { PerfRun(true, nullptr, 200, true, "warp_fresh_200"); }

// ---- 8. threads ----------------------------------------------------------

LCM_TEST("compositor.concurrent_set_input") {
    Comp comp;
    LCM_CHECK_HR(comp.hr);
    lcm_compositor* c = comp.c;
    lcm_frame* pool[3] = {SolidFrame(1920, 1080, kRed, 1, 1), SolidFrame(1280, 720, kGreen, 1, 1), SolidFrame(3840, 2160, kBlue, 1, 1)};
    std::atomic<bool> stop{false};
    std::atomic<long> sets{0};
    std::thread feeder([&] {
        unsigned n = 0;
        while (!stop.load()) {
            const int slot = static_cast<int>(n % 4);
            switch (n % 7) {
            case 0: lcm_compositor_set_input(c, slot, nullptr); break;
            case 1: { lcm_frame* f = SolidFrame(640, 360, kGreen, 2, n); lcm_compositor_set_input(c, slot, f); lcm_frame_release(f); break; }
            default: {
                lcm_frame* f = pool[n % 3];
                lcm_compositor_set_input(c, slot, f);
                break;
            }
            }
            ++n;
            sets.fetch_add(1);
        }
    });
    const lcm_scene_desc s = Scene({Layer(0, {0, 0, 0.5f, 0.5f}), Layer(1, {0.5f, 0, 0.5f, 0.5f}), Layer(2, {0, 0.5f, 0.5f, 0.5f}), Layer(3, {0.5f, 0.5f, 0.5f, 0.5f})});
    std::vector<uint8_t> bgra(640 * 360 * 4);
    PROCESS_MEMORY_COUNTERS_EX pm0{}, pm1{};
    bool ok = true;
    for (int i = 0; i < 500 && ok; ++i) {
        if (i == 50) GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pm0), sizeof(pm0));
        if (i % 2) {
            lcm_frame* out = nullptr;
            ok = SUCCEEDED(lcm_compositor_render_nv12(c, &s, nullptr, 0, 1280, 720, &out));
            if (out) lcm_frame_release(out);
        } else {
            ok = SUCCEEDED(lcm_compositor_render_bgra(c, &s, nullptr, 0, 640, 360, bgra.data(), 640 * 4));
        }
    }
    GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pm1), sizeof(pm1));
    stop = true;
    feeder.join();
    LCM_CHECK(ok);
    for (int i = 0; i < 4; ++i) lcm_compositor_set_input(c, i, nullptr);
    for (auto* f : pool) {
        LCM_CHECK_MSG(RefCount(f) == 1, "leaked frame reference (refs=%d)", RefCount(f));
        lcm_frame_release(f);
    }
    const double growth_mb = (static_cast<double>(pm1.PrivateUsage) - static_cast<double>(pm0.PrivateUsage)) / (1024.0 * 1024.0);
    LCM_METRIC("compositor.threads.set_input_calls", sets.load(), "calls");
    LCM_METRIC("compositor.threads.private_growth_mb", growth_mb, "MB");
    LCM_CHECK_MSG(growth_mb < 64, "private bytes grew by %.1f MB", growth_mb);
}

LCM_TEST("compositor.close_releases_inputs") {
    lcm_frame* f = SolidFrame(640, 360, kRed);
    {
        Comp comp;
        LCM_CHECK_HR(comp.hr);
        LCM_CHECK_HR(lcm_compositor_set_input(comp.c, 0, f));
        const lcm_scene_desc s = Scene({Layer(0, kFull)});
        Out o;
        LCM_CHECK_HR(Render(comp.c, &s, nullptr, 0, 640, 360, o));
        LCM_CHECK(RefCount(f) >= 2);
    }
    LCM_CHECK_MSG(RefCount(f) == 1, "refs after close = %d", RefCount(f));
    lcm_frame_release(f);
}
