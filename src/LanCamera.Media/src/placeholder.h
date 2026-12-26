// "接続待ち" placeholder image (GDI). Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include <cstdint>
#include <vector>

namespace lcm::comp {

// Draws the "接続待ち" placeholder for an input slot into a top-down BGRA buffer
// (stride = width * 4, alpha = 255): dark grey background and the caption (it can reach a meeting: no internal numbers).
// Returns false if GDI fails (the buffer is then filled with the plain background).
bool DrawPlaceholderBgra(int32_t width, int32_t height, std::vector<uint8_t>& out);

} // namespace lcm::comp
