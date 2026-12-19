// LanCamera virtual camera: "接続待ち" placeholder image. Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include <cstdint>
#include <vector>

namespace lcmvcam {

// Background grey (sRGB) of the placeholder and its BT.709 limited-range luma.
constexpr uint8_t kPlaceholderGrey = 48;
constexpr uint8_t kPlaceholderLuma = 57; // 16 + 219 * 48 / 255

// Renders the placeholder ("LanCamera 接続待ち" on a dark grey background) as tightly
// packed NV12 (BT.709 limited range) of width x height into out. Uses GDI on a memory
// DC only (no window, no screen DC), so it works in session 0 (Frame Server service).
// If text rendering fails the image is the plain grey background. Returns false only
// for invalid sizes / OOM.
bool RenderPlaceholderNv12(int32_t width, int32_t height, std::vector<uint8_t>& out);

// BGRA (top-down, 4 bytes/pixel) -> tightly packed NV12, BT.709 limited range.
void BgraToNv12(const uint8_t* bgra, int32_t bgra_stride, int32_t width, int32_t height, uint8_t* nv12);

} // namespace lcmvcam
