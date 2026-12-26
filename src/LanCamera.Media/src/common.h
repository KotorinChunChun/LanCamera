// Internal helpers for LanCamera.Media. Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include <windows.h>
#include <objbase.h>
#include <atomic>
#include <cstdint>
#include <string>
#include "lancamera_media.h"

namespace lcm {

// Thread-local last error message (exposed via lcm_last_error_message).
void SetLastErrorMessage(const wchar_t* fmt, ...);
void ClearLastErrorMessage();

// Returns hr after recording a message. Use: return Fail(hr, L"MFStartup failed");
lcm_result Fail(HRESULT hr, const wchar_t* what);

int64_t Now100ns();

// Internal frame object behind the opaque lcm_frame handle.
struct Frame {
    std::atomic<int32_t> refs{1};
    int32_t width = 0;
    int32_t height = 0;
    int32_t stride = 0;
    uint8_t* memory = nullptr; // single aligned allocation: Y then UV
    int64_t capture_100ns = 0;
    int64_t sequence = 0;
    uint64_t origin_id = 0;
    uint32_t flags = 0;

    uint8_t* Y() const { return memory; }
    uint8_t* UV() const { return memory + static_cast<size_t>(stride) * height; }
    size_t Bytes() const { return static_cast<size_t>(stride) * height * 3 / 2; }
};

inline Frame* AsFrame(lcm_frame* f) { return reinterpret_cast<Frame*>(f); }
inline const Frame* AsFrame(const lcm_frame* f) { return reinterpret_cast<const Frame*>(f); }
inline lcm_frame* AsHandle(Frame* f) { return reinterpret_cast<lcm_frame*>(f); }

// Allocates a frame (refcount 1). Returns nullptr on invalid size / OOM.
Frame* AllocFrame(int32_t width, int32_t height);
// Copies metadata (incl. sticky flags) from src to dst.
void CopyMeta(const Frame* src, Frame* dst);

// Simple RAII for a frame reference.
class FrameRef {
public:
    FrameRef() = default;
    explicit FrameRef(Frame* adopt) : f_(adopt) {}
    FrameRef(const FrameRef& o) : f_(o.f_) { if (f_) f_->refs.fetch_add(1); }
    FrameRef& operator=(const FrameRef& o) { if (this != &o) { Reset(); f_ = o.f_; if (f_) f_->refs.fetch_add(1); } return *this; }
    FrameRef(FrameRef&& o) noexcept : f_(o.f_) { o.f_ = nullptr; }
    FrameRef& operator=(FrameRef&& o) noexcept { if (this != &o) { Reset(); f_ = o.f_; o.f_ = nullptr; } return *this; }
    ~FrameRef() { Reset(); }
    void Reset();
    Frame* Get() const { return f_; }
    Frame* Detach() { Frame* t = f_; f_ = nullptr; return t; }
    explicit operator bool() const { return f_ != nullptr; }
    Frame* operator->() const { return f_; }
private:
    Frame* f_ = nullptr;
};

// BT.709 limited-range conversions (CPU).
void Nv12ToBgraScaled(const Frame* src, uint8_t* dst, int32_t dst_stride, int32_t dst_w, int32_t dst_h, const lcm_rect_f* region = nullptr);
void BgraToNv12(const uint8_t* bgra, int32_t stride, int32_t w, int32_t h, Frame* dst);
// Bilinear NV12 scale with optional normalised crop (CPU). dst must be allocated.
void Nv12ScaleCpu(const Frame* src, float cx, float cy, float cw, float ch, Frame* dst);

// COM apartment guard for internal worker threads (MTA).
class ComThread {
public:
    ComThread() { hr_ = CoInitializeEx(nullptr, COINIT_MULTITHREADED); }
    ~ComThread() { if (SUCCEEDED(hr_)) CoUninitialize(); }
    ComThread(const ComThread&) = delete;
    ComThread& operator=(const ComThread&) = delete;
private:
    HRESULT hr_;
};

} // namespace lcm
