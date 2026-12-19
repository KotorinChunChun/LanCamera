// Test pattern generator (paced thread + synchronous render). Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Static parts (bars, fine lines, captions, label) are drawn once with GDI into a
// BGRA DIB and converted to an NV12 base frame. Each frame copies the base and
// draws only the dynamic parts: measurement barcode (directly in NV12), moving
// object (NV12 fills) and the frame-number / time text (small GDI DIB -> NV12).
#include "common.h"
#include "cap_barcode.h"
#include "cap_internal.h"
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <new>
#include <string>
#include <thread>

using namespace lcm;
namespace bc = lcm::cap::barcode;

namespace lcm::cap {

static inline uint8_t Clamp8(int v) { return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v)); }

// BT.709 limited range (same coefficients as BgraToNv12).
static inline uint8_t RgbToY(int r, int g, int b) { return Clamp8(((47 * r + 157 * g + 16 * b + 128) >> 8) + 16); }
static inline uint8_t RgbToU(int r, int g, int b) { return Clamp8(((-26 * r - 87 * g + 112 * b + 128) >> 8) + 128); }
static inline uint8_t RgbToV(int r, int g, int b) { return Clamp8(((112 * r - 102 * g - 10 * b + 128) >> 8) + 128); }

// Converts a BGRA image into the sub-rectangle (x,y) of an NV12 frame. x, y, w, h even.
static void BgraToNv12Rect(const uint8_t* bgra, int stride, int w, int h, Frame* dst, int x, int y) {
    for (int r = 0; r < h; ++r) {
        const uint8_t* in = bgra + static_cast<size_t>(r) * stride;
        uint8_t* yo = dst->Y() + static_cast<size_t>(y + r) * dst->stride + x;
        for (int i = 0; i < w; ++i) yo[i] = RgbToY(in[i * 4 + 2], in[i * 4 + 1], in[i * 4]);
    }
    for (int r = 0; r < h / 2; ++r) {
        const uint8_t* i0 = bgra + static_cast<size_t>(r * 2) * stride;
        const uint8_t* i1 = i0 + stride;
        uint8_t* uvo = dst->UV() + static_cast<size_t>(y / 2 + r) * dst->stride + x;
        for (int i = 0; i < w / 2; ++i) {
            const int b = (i0[i * 8] + i0[i * 8 + 4] + i1[i * 8] + i1[i * 8 + 4] + 2) >> 2;
            const int g = (i0[i * 8 + 1] + i0[i * 8 + 5] + i1[i * 8 + 1] + i1[i * 8 + 5] + 2) >> 2;
            const int rr = (i0[i * 8 + 2] + i0[i * 8 + 6] + i1[i * 8 + 2] + i1[i * 8 + 6] + 2) >> 2;
            uvo[i * 2] = RgbToU(rr, g, b);
            uvo[i * 2 + 1] = RgbToV(rr, g, b);
        }
    }
}

// Fills a rectangle of an NV12 frame with an RGB colour (clipped, chroma on even bounds).
static void FillNv12(Frame* f, int x0, int y0, int x1, int y1, int r, int g, int b) {
    x0 = std::clamp(x0, 0, f->width);
    x1 = std::clamp(x1, 0, f->width);
    y0 = std::clamp(y0, 0, f->height);
    y1 = std::clamp(y1, 0, f->height);
    if (x1 <= x0 || y1 <= y0) return;
    const uint8_t Y = RgbToY(r, g, b), U = RgbToU(r, g, b), V = RgbToV(r, g, b);
    for (int y = y0; y < y1; ++y) memset(f->Y() + static_cast<size_t>(y) * f->stride + x0, Y, static_cast<size_t>(x1 - x0));
    const int cx0 = x0 / 2, cx1 = (x1 + 1) / 2, cy0 = y0 / 2, cy1 = (y1 + 1) / 2;
    for (int y = cy0; y < cy1; ++y) {
        uint8_t* uv = f->UV() + static_cast<size_t>(y) * f->stride;
        for (int x = cx0; x < cx1; ++x) {
            uv[x * 2] = U;
            uv[x * 2 + 1] = V;
        }
    }
}

// A top-down 32-bit GDI DIB.
class Dib {
public:
    Dib() = default;
    Dib(const Dib&) = delete;
    Dib& operator=(const Dib&) = delete;
    ~Dib() { Reset(); }
    bool Create(int w, int h) {
        Reset();
        dc_ = CreateCompatibleDC(nullptr);
        if (!dc_) return false;
        BITMAPINFO bi{};
        bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        bi.bmiHeader.biWidth = w;
        bi.bmiHeader.biHeight = -h;
        bi.bmiHeader.biPlanes = 1;
        bi.bmiHeader.biBitCount = 32;
        bi.bmiHeader.biCompression = BI_RGB;
        void* bits = nullptr;
        bmp_ = CreateDIBSection(dc_, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
        if (!bmp_) return false;
        old_ = SelectObject(dc_, bmp_);
        bits_ = static_cast<uint8_t*>(bits);
        w_ = w;
        h_ = h;
        SetBkMode(dc_, TRANSPARENT);
        return true;
    }
    void Reset() {
        if (dc_) {
            if (old_) SelectObject(dc_, old_);
            DeleteDC(dc_);
        }
        if (bmp_) DeleteObject(bmp_);
        dc_ = nullptr;
        bmp_ = nullptr;
        old_ = nullptr;
        bits_ = nullptr;
    }
    HDC Dc() const { return dc_; }
    uint8_t* Bits() const { return bits_; }
    int Stride() const { return w_ * 4; }
    int W() const { return w_; }
    int H() const { return h_; }
    void Fill(int x0, int y0, int x1, int y1, COLORREF c) const {
        RECT rc{x0, y0, x1, y1};
        HBRUSH br = CreateSolidBrush(c);
        FillRect(dc_, &rc, br);
        DeleteObject(br);
    }
    void Text(const wchar_t* s, int x0, int y0, int x1, int y1, HFONT font, COLORREF c, UINT fmt) const {
        RECT rc{x0, y0, x1, y1};
        HGDIOBJ old = SelectObject(dc_, font);
        SetTextColor(dc_, c);
        DrawTextW(dc_, s, -1, &rc, fmt | DT_NOPREFIX);
        SelectObject(dc_, old);
    }

private:
    HDC dc_ = nullptr;
    HBITMAP bmp_ = nullptr;
    HGDIOBJ old_ = nullptr;
    uint8_t* bits_ = nullptr;
    int w_ = 0, h_ = 0;
};

static HFONT MakeFont(const wchar_t* face, int px, int weight) {
    return CreateFontW(-std::max(px, 6), 0, 0, 0, weight, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                       ANTIALIASED_QUALITY, DEFAULT_PITCH, face);
}

static constexpr COLORREF kBg = RGB(36, 36, 44);

} // namespace lcm::cap

struct lcm_testsrc {
    lcm_testsrc_config cfg{};
    lcm_frame_callback on_frame = nullptr;
    void* user = nullptr;
    std::mutex render_mutex;
    FrameRef base;            // static NV12 background
    cap::Dib text_dib;        // dynamic text area
    HFONT text_font = nullptr;
    int text_x = 0, text_y = 0;
    int track_y0 = 0, track_y1 = 0;
    // Generator thread.
    std::thread worker;
    HANDLE stop_event = nullptr;
    std::atomic<int64_t> next_sequence{0};

    ~lcm_testsrc() {
        if (text_font) DeleteObject(text_font);
        if (stop_event) CloseHandle(stop_event);
    }
};

namespace lcm::cap {

static int Even(double v) { return static_cast<int>(v) & ~1; }

static HRESULT BuildStatic(lcm_testsrc* s) {
    const int W = s->cfg.width, H = s->cfg.height;
    Dib dib;
    if (!dib.Create(W, H)) return E_OUTOFMEMORY;
    dib.Fill(0, 0, W, H, kBg);

    // Label and caption (right of the barcode).
    const int lx = Even(W * 0.27);
    HFONT label_font = MakeFont(L"Yu Gothic UI", static_cast<int>(H * 0.07), FW_BOLD);
    std::wstring label = s->cfg.label[0] ? std::wstring(s->cfg.label) : std::wstring(L"LanCamera");
    dib.Text(label.c_str(), lx, static_cast<int>(H * 0.02), W - W / 50, static_cast<int>(H * 0.11), label_font, RGB(255, 255, 255),
             DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);
    DeleteObject(label_font);
    wchar_t caption[160];
    const double fps = s->cfg.fps_den > 0 ? static_cast<double>(s->cfg.fps_num) / s->cfg.fps_den : 0.0;
    swprintf_s(caption, L"テストパターン  %dx%d  %.2f fps  tag %04X", W, H, fps, s->cfg.source_tag & 0xFFFFu);
    HFONT cap_font = MakeFont(L"Yu Gothic UI", static_cast<int>(H * 0.035), FW_NORMAL);
    dib.Text(caption, lx, static_cast<int>(H * 0.20), W - W / 50, static_cast<int>(H * 0.26), cap_font, RGB(200, 200, 210),
             DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS);

    // 75% colour bars.
    static const COLORREF bars[] = {RGB(191, 191, 191), RGB(191, 191, 0), RGB(0, 191, 191), RGB(0, 191, 0),
                                    RGB(191, 0, 191),   RGB(191, 0, 0),   RGB(0, 0, 191)};
    const int by0 = static_cast<int>(H * 0.30), by1 = static_cast<int>(H * 0.52);
    for (int i = 0; i < 7; ++i) dib.Fill(W * i / 7, by0, W * (i + 1) / 7, by1, bars[i]);
    // Grey ramp under the bars.
    const int gy1 = static_cast<int>(H * 0.56);
    for (int i = 0; i < 16; ++i) {
        const int v = i * 255 / 15;
        dib.Fill(W * i / 16, by1, W * (i + 1) / 16, gy1, RGB(v, v, v));
    }

    // Fine detail: line pairs of 1..4 px (vertical and horizontal) on the left half.
    const int fy0 = static_cast<int>(H * 0.59), fy1 = static_cast<int>(H * 0.78);
    const int fh = (fy1 - fy0) / 2;
    for (int k = 1; k <= 4; ++k) {
        const int x0 = W * (k - 1) / 8, x1 = W * k / 8 - W / 100;
        for (int x = x0; x < x1; ++x)
            if (((x - x0) / k) % 2 == 0) dib.Fill(x, fy0, x + 1, fy0 + fh - 4, RGB(255, 255, 255));
        for (int y = fy0 + fh; y < fy1; ++y)
            if (((y - fy0 - fh) / k) % 2 == 0) dib.Fill(x0, y, x1, y + 1, RGB(255, 255, 255));
    }
    // Fine text samples at absolute pixel sizes on the right half.
    const int sizes[] = {10, 14, 20, std::max(24, H / 40)};
    int ty = fy0;
    for (int px : sizes) {
        HFONT f = MakeFont(L"Consolas", px, FW_NORMAL);
        wchar_t line[96];
        swprintf_s(line, L"%dpx 細字 ABCDEFabcdef 0123456789 解像度確認", px);
        dib.Text(line, W / 2, ty, W - W / 50, ty + px + 4, f, RGB(235, 235, 235), DT_LEFT | DT_SINGLELINE | DT_TOP);
        DeleteObject(f);
        ty += px + 6;
        if (ty > fy1) break;
    }

    // Track for the moving object, with second ticks.
    s->track_y0 = Even(H * 0.82);
    s->track_y1 = Even(H * 0.97);
    dib.Fill(0, s->track_y0, W, s->track_y1, RGB(60, 60, 72));
    for (int i = 0; i <= 8; ++i) {
        const int x = std::min(W - 2, W * i / 8);
        dib.Fill(x, s->track_y0, x + 2, s->track_y0 + (s->track_y1 - s->track_y0) / 4, RGB(150, 150, 160));
    }
    dib.Text(L"動体（4秒周期）", W / 100, s->track_y1 - static_cast<int>(H * 0.04), W / 2, s->track_y1, cap_font, RGB(170, 170, 180),
             DT_LEFT | DT_SINGLELINE | DT_BOTTOM);
    DeleteObject(cap_font);

    GdiFlush();
    Frame* f = AllocFrame(W, H);
    if (!f) return E_OUTOFMEMORY;
    BgraToNv12(dib.Bits(), dib.Stride(), W, H, f);
    s->base = FrameRef(f);

    // Dynamic text area: frame number and times.
    s->text_x = lx;
    s->text_y = Even(H * 0.12);
    const int tw = Even(W - lx - W / 50), th = std::max(2, Even(H * 0.075));
    if (tw < 2 || !s->text_dib.Create(tw, th)) return E_OUTOFMEMORY;
    s->text_font = MakeFont(L"Consolas", static_cast<int>(th * 0.8), FW_BOLD);
    return S_OK;
}

static void DrawBarcode(Frame* f, uint32_t seq, int64_t t, uint16_t tag) {
    const int W = f->width, H = f->height;
    auto cx = [&](int c) { return static_cast<int>(static_cast<int64_t>(c) * W / bc::kGridX); };
    auto cy = [&](int r) { return static_cast<int>(static_cast<int64_t>(r) * H / bc::kGridY); };
    // Ring (white) + neutral chroma over the whole block.
    FillNv12(f, cx(bc::kOrigin), cy(bc::kOrigin), cx(bc::kOrigin + bc::kBlockCols), cy(bc::kOrigin + bc::kBlockRows), 255, 255, 255);
    uint8_t payload[bc::kPayloadBytes];
    bc::Encode(seq, t, tag, payload);
    for (int row = 0; row < bc::kInnerRows; ++row) {
        for (int col = 0; col < bc::kInnerCols; ++col) {
            bool white;
            if (row == 0) white = (col & 1) != 0;
            else white = bc::BitOf(payload, (row - 1) * bc::kInnerCols + col);
            const uint8_t v = white ? bc::kWhite : bc::kBlack;
            const int x0 = cx(bc::InnerCellX(col)), x1 = cx(bc::InnerCellX(col) + 1);
            const int y0 = cy(bc::InnerCellY(row)), y1 = cy(bc::InnerCellY(row) + 1);
            for (int y = y0; y < y1; ++y) memset(f->Y() + static_cast<size_t>(y) * f->stride + x0, v, static_cast<size_t>(x1 - x0));
        }
    }
}

static Frame* Render(lcm_testsrc* s, int64_t sequence) {
    std::lock_guard<std::mutex> lock(s->render_mutex);
    const int64_t t = Now100ns();
    Frame* f = AllocFrameUninit(s->cfg.width, s->cfg.height);
    if (!f) return nullptr;
    memcpy(f->memory, s->base->memory, f->Bytes());
    const int W = f->width;

    // Moving object: a box crossing the track every 4 s (by sequence, so it is deterministic).
    const double fps = static_cast<double>(s->cfg.fps_num) / s->cfg.fps_den;
    const int64_t period = std::max<int64_t>(1, static_cast<int64_t>(std::llround(fps * 4)));
    const double phase = static_cast<double>(sequence % period) / period;
    const int bw = std::max(2, W / 16);
    const int bx = static_cast<int>(phase * (W - bw));
    FillNv12(f, bx, s->track_y0 + 4, bx + bw, s->track_y1 - 4, 255, 200, 40);
    FillNv12(f, bx + bw / 2 - 1, s->track_y0, bx + bw / 2 + 1, s->track_y1, 20, 20, 20);

    // Frame number and time text.
    SYSTEMTIME st;
    GetLocalTime(&st);
    wchar_t text[128];
    swprintf_s(text, L"#%08lld  %02u:%02u:%02u.%03u  t=%.4fs", static_cast<long long>(sequence), st.wHour, st.wMinute, st.wSecond,
               st.wMilliseconds, t / 1e7);
    Dib& d = s->text_dib;
    d.Fill(0, 0, d.W(), d.H(), kBg);
    d.Text(text, 0, 0, d.W(), d.H(), s->text_font, RGB(255, 255, 120), DT_LEFT | DT_SINGLELINE | DT_VCENTER);
    GdiFlush();
    BgraToNv12Rect(d.Bits(), d.Stride(), d.W(), d.H(), f, s->text_x, s->text_y);

    DrawBarcode(f, static_cast<uint32_t>(sequence), t, static_cast<uint16_t>(s->cfg.source_tag & 0xFFFFu));
    f->capture_100ns = t;
    f->sequence = sequence;
    f->origin_id = s->cfg.origin_id;
    f->flags = LCM_FRAME_FLAG_TEST_PATTERN;
    return f;
}

static void GeneratorMain(lcm_testsrc* s) {
    ComThread com;
    HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (!timer) timer = CreateWaitableTimerExW(nullptr, nullptr, 0, TIMER_ALL_ACCESS);
    const double period = 1e7 * s->cfg.fps_den / s->cfg.fps_num;
    const int64_t start = Now100ns();
    int64_t slot = 0;
    for (;;) {
        const int64_t due = start + static_cast<int64_t>(std::llround(slot * period));
        const int64_t now = Now100ns();
        if (due > now && timer) {
            LARGE_INTEGER rel;
            rel.QuadPart = -(due - now);
            SetWaitableTimer(timer, &rel, 0, nullptr, nullptr, FALSE);
            HANDLE hs[2] = {s->stop_event, timer};
            if (WaitForMultipleObjects(2, hs, FALSE, INFINITE) == WAIT_OBJECT_0) break;
        } else if (WaitForSingleObject(s->stop_event, 0) == WAIT_OBJECT_0) {
            break;
        }
        Frame* f = Render(s, s->next_sequence.fetch_add(1));
        if (f) {
            if (s->on_frame) s->on_frame(s->user, AsHandle(f));
            lcm_frame_release(AsHandle(f));
        }
        ++slot;
        // Behind by more than one period: skip the missed slots instead of bursting.
        const int64_t after = Now100ns();
        const int64_t current = static_cast<int64_t>((after - start) / period);
        if (current > slot) slot = current;
    }
    if (timer) CloseHandle(timer);
}

} // namespace lcm::cap

LCM_API lcm_result LCM_CALL lcm_testsrc_create(const lcm_testsrc_config* config, lcm_frame_callback on_frame, void* user, lcm_testsrc** out_src) {
    if (!out_src) return E_POINTER;
    *out_src = nullptr;
    if (!config) return E_POINTER;
    if (config->width < 64 || config->height < 36 || config->width > 8192 || config->height > 8192 || (config->width & 1) ||
        (config->height & 1) || config->fps_num <= 0 || config->fps_den <= 0 ||
        static_cast<double>(config->fps_num) / config->fps_den > 240.0)
        return Fail(E_INVALIDARG, L"invalid test pattern size or rate");
    auto* s = new (std::nothrow) lcm_testsrc();
    if (!s) return E_OUTOFMEMORY;
    s->cfg = *config;
    s->cfg.label[ARRAYSIZE(s->cfg.label) - 1] = 0;
    s->on_frame = on_frame;
    s->user = user;
    s->stop_event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    const HRESULT hr = s->stop_event ? cap::BuildStatic(s) : E_OUTOFMEMORY;
    if (FAILED(hr)) {
        delete s;
        return Fail(hr, L"test pattern initialisation failed");
    }
    *out_src = s;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_testsrc_start(lcm_testsrc* src) {
    if (!src) return E_POINTER;
    if (src->worker.joinable()) return S_FALSE;
    ResetEvent(src->stop_event);
    try {
        src->worker = std::thread(cap::GeneratorMain, src);
    } catch (...) {
        return Fail(E_OUTOFMEMORY, L"cannot start generator thread");
    }
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_testsrc_stop(lcm_testsrc* src) {
    if (!src) return E_POINTER;
    if (!src->worker.joinable()) return S_FALSE;
    SetEvent(src->stop_event);
    src->worker.join();
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_testsrc_render(lcm_testsrc* src, int64_t sequence, lcm_frame** out_frame) {
    if (!out_frame) return E_POINTER;
    *out_frame = nullptr;
    if (!src) return E_POINTER;
    Frame* f = cap::Render(src, sequence);
    if (!f) return Fail(E_OUTOFMEMORY, L"render failed");
    *out_frame = AsHandle(f);
    return S_OK;
}

LCM_API void LCM_CALL lcm_testsrc_close(lcm_testsrc* src) {
    if (!src) return;
    lcm_testsrc_stop(src);
    delete src;
}
