// "接続待ち" placeholder image (GDI). Copyright (c) 2026 KotorinChunChun. MIT License.
#include "placeholder.h"
#include <windows.h>
#include <cstring>
#include <cwchar>

namespace lcm::comp {

namespace {
constexpr uint8_t kBackground = 0x2C; // dark grey (sRGB 44)

void FillBackground(std::vector<uint8_t>& out) {
    for (size_t i = 0; i + 3 < out.size(); i += 4) {
        out[i] = kBackground;
        out[i + 1] = kBackground;
        out[i + 2] = kBackground;
        out[i + 3] = 255;
    }
}

HFONT MakeFont(int height, int weight) {
    LOGFONTW lf{};
    lf.lfHeight = -height;
    lf.lfWeight = weight;
    lf.lfCharSet = SHIFTJIS_CHARSET;
    lf.lfQuality = ANTIALIASED_QUALITY; // grayscale AA: no colour fringes after scaling
    wcscpy_s(lf.lfFaceName, L"Yu Gothic UI");
    return CreateFontIndirectW(&lf);
}
} // namespace

bool DrawPlaceholderBgra(int32_t slot, int32_t width, int32_t height, std::vector<uint8_t>& out) {
    out.assign(static_cast<size_t>(width) * height * 4, 0);
    FillBackground(out);
    if (width < 16 || height < 16) return true;

    BITMAPINFO bi{};
    bi.bmiHeader.biSize = sizeof(bi.bmiHeader);
    bi.bmiHeader.biWidth = width;
    bi.bmiHeader.biHeight = -height; // top-down
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    void* bits = nullptr;
    HDC dc = CreateCompatibleDC(nullptr);
    if (!dc) return false;
    HBITMAP bmp = CreateDIBSection(dc, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!bmp || !bits) {
        DeleteDC(dc);
        return false;
    }
    HGDIOBJ old_bmp = SelectObject(dc, bmp);
    std::memcpy(bits, out.data(), out.size());

    SetBkMode(dc, TRANSPARENT);
    // Frame line so the slot area is recognisable inside a split screen.
    {
        const int t = height / 120 > 1 ? height / 120 : 1;
        HBRUSH frame = CreateSolidBrush(RGB(0x50, 0x50, 0x50));
        RECT r{0, 0, width, t};
        FillRect(dc, &r, frame);
        r = {0, height - t, width, height};
        FillRect(dc, &r, frame);
        r = {0, 0, t, height};
        FillRect(dc, &r, frame);
        r = {width - t, 0, width, height};
        FillRect(dc, &r, frame);
        DeleteObject(frame);
    }

    HFONT big = MakeFont(height / 6, FW_SEMIBOLD);
    HFONT small = MakeFont(height / 14, FW_NORMAL);
    bool ok = big && small;
    if (ok) {
        RECT r1{0, height * 33 / 100, width, height * 58 / 100};
        HGDIOBJ old_font = SelectObject(dc, big);
        SetTextColor(dc, RGB(0xDC, 0xDC, 0xDC));
        DrawTextW(dc, L"接続待ち", -1, &r1, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
        SelectObject(dc, small);
        wchar_t label[32];
        swprintf_s(label, L"スロット %d", slot);
        RECT r2{0, height * 60 / 100, width, height * 72 / 100};
        SetTextColor(dc, RGB(0xA0, 0xA0, 0xA0));
        DrawTextW(dc, label, -1, &r2, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
        SelectObject(dc, old_font);
    }
    GdiFlush();
    std::memcpy(out.data(), bits, out.size());
    for (size_t i = 3; i < out.size(); i += 4) out[i] = 255; // GDI leaves alpha undefined

    if (big) DeleteObject(big);
    if (small) DeleteObject(small);
    SelectObject(dc, old_bmp);
    DeleteObject(bmp);
    DeleteDC(dc);
    return ok;
}

} // namespace lcm::comp
