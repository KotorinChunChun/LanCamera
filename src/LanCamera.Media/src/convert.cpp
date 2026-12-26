// CPU colour conversion and scaling (BT.709 limited range). Copyright (c) 2026 KotorinChunChun. MIT License.
#include "common.h"
#include <algorithm>
#include <cmath>
#include <vector>

namespace lcm {

static inline uint8_t Clamp8(int v) { return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v)); }

// Fixed-point BT.709 limited range.
// R = 1.164(Y-16) + 1.793(V-128)
// G = 1.164(Y-16) - 0.213(U-128) - 0.533(V-128)
// B = 1.164(Y-16) + 2.112(U-128)
static inline void YuvToRgb(int y, int u, int v, uint8_t* out_bgra) {
    const int c = (y - 16) * 298;
    const int d = u - 128;
    const int e = v - 128;
    out_bgra[2] = Clamp8((c + 459 * e + 128) >> 8);
    out_bgra[1] = Clamp8((c - 55 * d - 136 * e + 128) >> 8);
    out_bgra[0] = Clamp8((c + 541 * d + 128) >> 8);
    out_bgra[3] = 255;
}

void Nv12ToBgraScaled(const Frame* src, uint8_t* dst, int32_t dst_stride, int32_t dst_w, int32_t dst_h, const lcm_rect_f* region) {
    const int sw = src->width, sh = src->height;
    // The shown part of the source in pixels; the whole picture without a region.
    const double left = region ? region->x * sw : 0, top = region ? region->y * sh : 0;
    const double part_w = region ? region->w * sw : sw, part_h = region ? region->h * sh : sh;
    // Bilinear on Y, nearest on chroma (sufficient for UI monitors).
    std::vector<int> x0(dst_w), x1(dst_w), fx(dst_w);
    for (int x = 0; x < dst_w; ++x) {
        const double sx = left + (x + 0.5) * part_w / dst_w - 0.5;
        int ix = static_cast<int>(std::floor(sx));
        const double f = sx - ix;
        x0[x] = std::clamp(ix, 0, sw - 1);
        x1[x] = std::clamp(ix + 1, 0, sw - 1);
        fx[x] = static_cast<int>(f * 256);
    }
    for (int y = 0; y < dst_h; ++y) {
        const double sy = top + (y + 0.5) * part_h / dst_h - 0.5;
        int iy = static_cast<int>(std::floor(sy));
        const int fy = static_cast<int>((sy - iy) * 256);
        const int y0 = std::clamp(iy, 0, sh - 1), y1 = std::clamp(iy + 1, 0, sh - 1);
        const uint8_t* r0 = src->Y() + static_cast<size_t>(y0) * src->stride;
        const uint8_t* r1 = src->Y() + static_cast<size_t>(y1) * src->stride;
        const int cy = std::clamp(static_cast<int>(top + (y + 0.5) * part_h / dst_h) / 2, 0, sh / 2 - 1);
        const uint8_t* uvr = src->UV() + static_cast<size_t>(cy) * src->stride;
        uint8_t* out = dst + static_cast<size_t>(y) * dst_stride;
        for (int x = 0; x < dst_w; ++x) {
            const int a = r0[x0[x]] * (256 - fx[x]) + r0[x1[x]] * fx[x];
            const int b = r1[x0[x]] * (256 - fx[x]) + r1[x1[x]] * fx[x];
            const int yy = (a * (256 - fy) + b * fy + 32768) >> 16;
            const int cx = std::clamp(static_cast<int>(left + (x + 0.5) * part_w / dst_w) / 2, 0, sw / 2 - 1);
            YuvToRgb(yy, uvr[cx * 2], uvr[cx * 2 + 1], out + x * 4);
        }
    }
}

void BgraToNv12(const uint8_t* bgra, int32_t stride, int32_t w, int32_t h, Frame* dst) {
    // Y  =  0.1826R + 0.6142G + 0.0620B + 16
    // U  = -0.1006R - 0.3386G + 0.4392B + 128
    // V  =  0.4392R - 0.3989G - 0.0403B + 128
    for (int y = 0; y < h; ++y) {
        const uint8_t* in = bgra + static_cast<size_t>(y) * stride;
        uint8_t* yo = dst->Y() + static_cast<size_t>(y) * dst->stride;
        for (int x = 0; x < w; ++x) {
            const int b = in[x * 4], g = in[x * 4 + 1], r = in[x * 4 + 2];
            yo[x] = Clamp8(((47 * r + 157 * g + 16 * b + 128) >> 8) + 16);
        }
    }
    for (int y = 0; y < h / 2; ++y) {
        const uint8_t* i0 = bgra + static_cast<size_t>(y * 2) * stride;
        const uint8_t* i1 = i0 + stride;
        uint8_t* uvo = dst->UV() + static_cast<size_t>(y) * dst->stride;
        for (int x = 0; x < w / 2; ++x) {
            int b = 0, g = 0, r = 0;
            for (int k = 0; k < 2; ++k) {
                b += i0[(x * 2 + k) * 4] + i1[(x * 2 + k) * 4];
                g += i0[(x * 2 + k) * 4 + 1] + i1[(x * 2 + k) * 4 + 1];
                r += i0[(x * 2 + k) * 4 + 2] + i1[(x * 2 + k) * 4 + 2];
            }
            b /= 4; g /= 4; r /= 4;
            uvo[x * 2] = Clamp8(((-26 * r - 87 * g + 112 * b + 128) >> 8) + 128);
            uvo[x * 2 + 1] = Clamp8(((112 * r - 102 * g - 10 * b + 128) >> 8) + 128);
        }
    }
}

static void ScalePlane(const uint8_t* src, int src_stride, int src_w, int src_h, double ox, double oy, double cw, double ch,
                       uint8_t* dst, int dst_stride, int dst_w, int dst_h, int channels) {
    // Bilinear, operating on pixel units of the plane. channels = 1 (Y) or 2 (UV interleaved).
    std::vector<int> xi(dst_w), xf(dst_w);
    for (int x = 0; x < dst_w; ++x) {
        double sx = ox + (x + 0.5) * cw / dst_w - 0.5;
        sx = std::clamp(sx, 0.0, static_cast<double>(src_w - 1));
        const int ix = std::min(static_cast<int>(sx), src_w - 2 >= 0 ? src_w - 2 : 0);
        xi[x] = ix;
        xf[x] = static_cast<int>((sx - ix) * 256);
    }
    for (int y = 0; y < dst_h; ++y) {
        double sy = oy + (y + 0.5) * ch / dst_h - 0.5;
        sy = std::clamp(sy, 0.0, static_cast<double>(src_h - 1));
        const int iy = std::min(static_cast<int>(sy), src_h - 2 >= 0 ? src_h - 2 : 0);
        const int fy = static_cast<int>((sy - iy) * 256);
        const uint8_t* r0 = src + static_cast<size_t>(iy) * src_stride;
        const uint8_t* r1 = src + static_cast<size_t>(std::min(iy + 1, src_h - 1)) * src_stride;
        uint8_t* out = dst + static_cast<size_t>(y) * dst_stride;
        for (int x = 0; x < dst_w; ++x) {
            const int ix = xi[x];
            const int ix1 = std::min(ix + 1, src_w - 1);
            for (int c = 0; c < channels; ++c) {
                const int a = r0[ix * channels + c] * (256 - xf[x]) + r0[ix1 * channels + c] * xf[x];
                const int b = r1[ix * channels + c] * (256 - xf[x]) + r1[ix1 * channels + c] * xf[x];
                out[x * channels + c] = static_cast<uint8_t>((a * (256 - fy) + b * fy + 32768) >> 16);
            }
        }
    }
}

void Nv12ScaleCpu(const Frame* src, float cx, float cy, float cw, float ch, Frame* dst) {
    cx = std::clamp(cx, 0.0f, 1.0f);
    cy = std::clamp(cy, 0.0f, 1.0f);
    cw = std::clamp(cw, 0.0f, 1.0f - cx);
    ch = std::clamp(ch, 0.0f, 1.0f - cy);
    if (cw <= 0.0f || ch <= 0.0f) { cx = cy = 0.0f; cw = ch = 1.0f; }
    ScalePlane(src->Y(), src->stride, src->width, src->height, cx * src->width, cy * src->height, cw * src->width,
               ch * src->height, dst->Y(), dst->stride, dst->width, dst->height, 1);
    ScalePlane(src->UV(), src->stride, src->width / 2, src->height / 2, cx * src->width / 2, cy * src->height / 2,
               cw * src->width / 2, ch * src->height / 2, dst->UV(), dst->stride, dst->width / 2, dst->height / 2, 2);
    CopyMeta(src, dst);
}

} // namespace lcm
