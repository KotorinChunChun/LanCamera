// LanCamera virtual camera: "接続待ち" placeholder image. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "placeholder.h"
#include <windows.h>
#include <algorithm>
#include <cstring>
#include <new>

namespace lcmvcam {

static inline uint8_t Clamp8(int v) { return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v)); }

void BgraToNv12(const uint8_t* bgra, int32_t bgra_stride, int32_t width, int32_t height, uint8_t* nv12) {
    // Fixed point (x 2^16) BT.709 limited range coefficients.
    // Y  = 16  + ( 0.2126 R + 0.7152 G + 0.0722 B) * 219/255
    // Cb = 128 + (-0.1146 R - 0.3854 G + 0.5    B) * 224/255
    // Cr = 128 + ( 0.5    R - 0.4542 G - 0.0458 B) * 224/255
    constexpr int kYR = 11966, kYG = 40254, kYB = 4064;
    constexpr int kUR = -6596, kUG = -22182, kUB = 28779;
    constexpr int kVR = 28779, kVG = -26142, kVB = -2636;
    uint8_t* y_plane = nv12;
    uint8_t* uv_plane = nv12 + static_cast<size_t>(width) * height;
    for (int32_t r = 0; r < height; ++r) {
        const uint8_t* s = bgra + static_cast<size_t>(r) * bgra_stride;
        uint8_t* d = y_plane + static_cast<size_t>(r) * width;
        for (int32_t c = 0; c < width; ++c) {
            const int b = s[c * 4 + 0], g = s[c * 4 + 1], rr = s[c * 4 + 2];
            d[c] = Clamp8(16 + ((kYR * rr + kYG * g + kYB * b + 32768) >> 16));
        }
    }
    for (int32_t r = 0; r < height / 2; ++r) {
        const uint8_t* s0 = bgra + static_cast<size_t>(r * 2) * bgra_stride;
        const uint8_t* s1 = s0 + bgra_stride;
        uint8_t* d = uv_plane + static_cast<size_t>(r) * width;
        for (int32_t c = 0; c < width / 2; ++c) {
            const int i = c * 8;
            const int b = (s0[i + 0] + s0[i + 4] + s1[i + 0] + s1[i + 4] + 2) >> 2;
            const int g = (s0[i + 1] + s0[i + 5] + s1[i + 1] + s1[i + 5] + 2) >> 2;
            const int rr = (s0[i + 2] + s0[i + 6] + s1[i + 2] + s1[i + 6] + 2) >> 2;
            d[c * 2 + 0] = Clamp8(128 + ((kUR * rr + kUG * g + kUB * b + 32768) >> 16));
            d[c * 2 + 1] = Clamp8(128 + ((kVR * rr + kVG * g + kVB * b + 32768) >> 16));
        }
    }
}

static void DrawLabel(HDC dc, int32_t width, int32_t height) {
    // Font candidates present on every Windows 11 installation (system font
    // directory, loaded in every session including session 0). GDI font mapping
    // falls back further if none matches.
    static const wchar_t* const kFaces[] = {L"Yu Gothic UI", L"Meiryo UI", L"MS UI Gothic"};
    const int px = std::max(12, height / 11);
    HFONT font = nullptr;
    for (const wchar_t* face : kFaces) {
        font = CreateFontW(-px, 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, SHIFTJIS_CHARSET, OUT_TT_PRECIS,
                           CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY, DEFAULT_PITCH | FF_SWISS, face);
        if (font) break;
    }
    if (!font) return;
    HGDIOBJ old_font = SelectObject(dc, font);
    SetBkMode(dc, TRANSPARENT);
    SetTextColor(dc, RGB(232, 232, 232));
    RECT rc{0, 0, width, height};
    static const wchar_t kText[] = L"LanCamera \x63A5\x7D9A\x5F85\x3061"; // "LanCamera 接続待ち"
    DrawTextW(dc, kText, -1, &rc, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
    // Thin accent bar under the text, so the image is recognisable even if the
    // font could not be rasterised.
    const int bar_w = width / 4;
    const int bar_h = std::max(2, height / 180);
    RECT bar{(width - bar_w) / 2, height / 2 + px, (width + bar_w) / 2, height / 2 + px + bar_h};
    HBRUSH brush = CreateSolidBrush(RGB(0, 120, 212));
    if (brush) {
        FillRect(dc, &bar, brush);
        DeleteObject(brush);
    }
    SelectObject(dc, old_font);
    DeleteObject(font);
}

bool RenderPlaceholderNv12(int32_t width, int32_t height, std::vector<uint8_t>& out) {
    if (width < 16 || height < 16 || (width & 1) || (height & 1) || width > 8192 || height > 8192) return false;
    const size_t nv12_bytes = static_cast<size_t>(width) * height * 3 / 2;
    try {
        out.assign(nv12_bytes, 0);
    } catch (const std::bad_alloc&) {
        return false;
    }
    // Default: plain grey (used if GDI is unavailable).
    std::memset(out.data(), kPlaceholderLuma, static_cast<size_t>(width) * height);
    std::memset(out.data() + static_cast<size_t>(width) * height, 128, static_cast<size_t>(width) * height / 2);

    BITMAPINFO bi{};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = width;
    bi.bmiHeader.biHeight = -height; // top-down
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    HDC dc = CreateCompatibleDC(nullptr); // memory DC, no desktop/window station access needed
    if (!dc) return true;
    void* bits = nullptr;
    HBITMAP bmp = CreateDIBSection(dc, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!bmp || !bits) {
        if (bmp) DeleteObject(bmp);
        DeleteDC(dc);
        return true;
    }
    HGDIOBJ old_bmp = SelectObject(dc, bmp);
    auto* px = static_cast<uint32_t*>(bits);
    const uint32_t grey = 0xFF000000u | (uint32_t{kPlaceholderGrey} << 16) | (uint32_t{kPlaceholderGrey} << 8) | kPlaceholderGrey;
    std::fill(px, px + static_cast<size_t>(width) * height, grey);
    DrawLabel(dc, width, height);
    GdiFlush();
    BgraToNv12(static_cast<const uint8_t*>(bits), width * 4, width, height, out.data());
    SelectObject(dc, old_bmp);
    DeleteObject(bmp);
    DeleteDC(dc);
    return true;
}

} // namespace lcmvcam
