// Measurement barcode layout shared by the test pattern generator and the meter.
// Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Geometry is defined in normalised units of the test image so it survives any
// scaling (also anisotropic stretching into a compositor layer):
//   cell width  = image width  / 80   (24 px at 1920, 4 px at 320)
//   cell height = image height / 45   (24 px at 1080, 4 px at 180)
// The block starts at cell (1,1): a 1-cell white ring around 16 x 9 inner cells.
//   inner row 0      : reference row, alternating black / white (threshold + alignment check)
//   inner rows 1..8  : 128 data bits, bit i at column i % 16, row 1 + i / 16, white = 1
// Payload (16 bytes, little-endian): sequence u32, capture_100ns low 48 bits,
// source_tag u16, CRC-32 (IEEE) of the first 12 bytes.
// Cells are pure black (Y=16) / white (Y=235) with neutral chroma: only luma is read.
#pragma once
#include <cstdint>

namespace lcm::cap::barcode {

inline constexpr int kGridX = 80;      // cells across the image
inline constexpr int kGridY = 45;      // cells down the image
inline constexpr int kOrigin = 1;      // block origin (cells)
inline constexpr int kInnerCols = 16;
inline constexpr int kInnerRows = 9;   // 1 reference + 8 data
inline constexpr int kBlockCols = kInnerCols + 2;
inline constexpr int kBlockRows = kInnerRows + 2;
inline constexpr int kPayloadBytes = 16;
inline constexpr uint8_t kBlack = 16;
inline constexpr uint8_t kWhite = 235;

// Cell index (in image cells) of inner cell (col,row).
inline constexpr int InnerCellX(int col) { return kOrigin + 1 + col; }
inline constexpr int InnerCellY(int row) { return kOrigin + 1 + row; }

inline uint32_t Crc32(const uint8_t* data, int n) {
    uint32_t crc = 0xFFFFFFFFu;
    for (int i = 0; i < n; ++i) {
        crc ^= data[i];
        for (int k = 0; k < 8; ++k) crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
    }
    return ~crc;
}

inline void Encode(uint32_t sequence, int64_t capture_100ns, uint16_t tag, uint8_t out[kPayloadBytes]) {
    const uint64_t t = static_cast<uint64_t>(capture_100ns);
    for (int i = 0; i < 4; ++i) out[i] = static_cast<uint8_t>(sequence >> (8 * i));
    for (int i = 0; i < 6; ++i) out[4 + i] = static_cast<uint8_t>(t >> (8 * i));
    out[10] = static_cast<uint8_t>(tag);
    out[11] = static_cast<uint8_t>(tag >> 8);
    const uint32_t crc = Crc32(out, 12);
    for (int i = 0; i < 4; ++i) out[12 + i] = static_cast<uint8_t>(crc >> (8 * i));
}

inline bool BitOf(const uint8_t payload[kPayloadBytes], int i) { return (payload[i >> 3] >> (i & 7)) & 1; }

// Restores a full timestamp from its low 48 bits using a reference time near it.
inline int64_t RestoreTime(uint64_t low48, int64_t now) {
    constexpr int64_t span = int64_t{1} << 48;
    const int64_t base = now & ~(span - 1);
    int64_t t = base | static_cast<int64_t>(low48);
    if (t > now + span / 2) t -= span;
    else if (t < now - span / 2) t += span;
    return t;
}

} // namespace lcm::cap::barcode
