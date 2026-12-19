// Measurement barcode reader. Copyright (c) 2026 KotorinChunChun. MIT License.
// See cap_barcode.h for the layout. Reading samples the luma of the central part of
// every cell, thresholds against the reference row, and verifies the CRC. Small
// misregistrations (layer rounding, scaler phase) are handled by trying offsets of
// a quarter cell around the nominal grid.
#include "common.h"
#include "cap_barcode.h"
#include <algorithm>
#include <cmath>

using namespace lcm;
namespace bc = lcm::cap::barcode;

namespace lcm::cap {

struct Grid {
    double x0, y0, cw, ch; // region origin (px) and cell size (px)
};

// Mean luma over the central half of a cell.
static double CellMean(const Frame* f, const Grid& g, int cell_x, int cell_y, double dx, double dy) {
    const double cx = g.x0 + (cell_x + 0.5 + dx) * g.cw, cy = g.y0 + (cell_y + 0.5 + dy) * g.ch;
    const double hx = std::max(0.5, g.cw * 0.25), hy = std::max(0.5, g.ch * 0.25);
    int x0 = static_cast<int>(std::floor(cx - hx)), x1 = static_cast<int>(std::ceil(cx + hx));
    int y0 = static_cast<int>(std::floor(cy - hy)), y1 = static_cast<int>(std::ceil(cy + hy));
    x0 = std::clamp(x0, 0, f->width - 1);
    y0 = std::clamp(y0, 0, f->height - 1);
    x1 = std::clamp(x1, x0 + 1, f->width);
    y1 = std::clamp(y1, y0 + 1, f->height);
    int64_t sum = 0;
    for (int y = y0; y < y1; ++y) {
        const uint8_t* row = f->Y() + static_cast<size_t>(y) * f->stride;
        for (int x = x0; x < x1; ++x) sum += row[x];
    }
    return static_cast<double>(sum) / (static_cast<double>(x1 - x0) * (y1 - y0));
}

static bool TryRead(const Frame* f, const Grid& g, double dx, double dy, uint8_t payload[bc::kPayloadBytes]) {
    // Reference row: even columns black, odd columns white. Every pair must contrast.
    double black = 0, white = 0;
    double min_white = 1e9, max_black = -1e9;
    for (int col = 0; col < bc::kInnerCols; ++col) {
        const double v = CellMean(f, g, bc::InnerCellX(col), bc::InnerCellY(0), dx, dy);
        if (col & 1) {
            white += v;
            min_white = std::min(min_white, v);
        } else {
            black += v;
            max_black = std::max(max_black, v);
        }
    }
    black /= bc::kInnerCols / 2;
    white /= bc::kInnerCols / 2;
    if (white - black < 40.0 || min_white <= max_black) return false;
    const double threshold = (black + white) / 2;
    std::fill(payload, payload + bc::kPayloadBytes, uint8_t{0});
    for (int i = 0; i < bc::kPayloadBytes * 8; ++i) {
        const int col = i % bc::kInnerCols, row = 1 + i / bc::kInnerCols;
        if (CellMean(f, g, bc::InnerCellX(col), bc::InnerCellY(row), dx, dy) > threshold) payload[i >> 3] |= static_cast<uint8_t>(1u << (i & 7));
    }
    const uint32_t crc = bc::Crc32(payload, 12);
    const uint32_t got = payload[12] | (payload[13] << 8) | (payload[14] << 16) | (static_cast<uint32_t>(payload[15]) << 24);
    return crc == got;
}

} // namespace lcm::cap

LCM_API lcm_result LCM_CALL lcm_meter_read(const lcm_frame* frame, const lcm_rect_f* region, lcm_meter_result* out_result) {
    if (!frame || !out_result) return E_POINTER;
    *out_result = {};
    const Frame* f = AsFrame(frame);
    double rx = 0, ry = 0, rw = f->width, rh = f->height;
    if (region) {
        if (!(region->w > 0.0f) || !(region->h > 0.0f) || region->x < 0.0f || region->y < 0.0f || region->x + region->w > 1.0001f ||
            region->y + region->h > 1.0001f)
            return E_INVALIDARG;
        rx = region->x * f->width;
        ry = region->y * f->height;
        rw = region->w * f->width;
        rh = region->h * f->height;
    }
    const cap::Grid g{rx, ry, rw / bc::kGridX, rh / bc::kGridY};
    if (g.cw < 1.5 || g.ch < 1.5) return S_FALSE; // too small to read
    static const double offsets[] = {0.0, -0.25, 0.25};
    uint8_t payload[bc::kPayloadBytes];
    for (double dy : offsets) {
        for (double dx : offsets) {
            if (!cap::TryRead(f, g, dx, dy, payload)) continue;
            uint32_t seq = 0;
            uint64_t t48 = 0;
            for (int i = 0; i < 4; ++i) seq |= static_cast<uint32_t>(payload[i]) << (8 * i);
            for (int i = 0; i < 6; ++i) t48 |= static_cast<uint64_t>(payload[4 + i]) << (8 * i);
            out_result->valid = 1;
            out_result->sequence = seq;
            out_result->source_tag = static_cast<uint32_t>(payload[10] | (payload[11] << 8));
            out_result->capture_100ns = bc::RestoreTime(t48, Now100ns());
            return S_OK;
        }
    }
    return S_FALSE;
}
