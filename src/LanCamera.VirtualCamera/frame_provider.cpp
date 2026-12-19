// LanCamera virtual camera: picks the image for each output tick. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "frame_provider.h"
#include "placeholder.h"
#include <new>
#include <utility>

namespace lcmvcam {

constexpr int64_t kReopenInterval100ns = 10'000'000; // retry creating the section once per second

void FrameProvider::Open(const std::wstring& channel) {
    channel_ = channel;
    last_open_attempt_ = lcvcam::Now100ns();
    (void)consumer_.Create(channel_.c_str(), false);
    if (consumer_.IsOpen()) consumer_.SetRequest(width_, height_, active_);
}

void FrameProvider::Close() {
    consumer_.Close();
    has_frame_ = false;
}

bool FrameProvider::Configure(int32_t width, int32_t height, bool active) {
    if (width <= 0 || height <= 0 || width > lcvcam::kMaxWidth || height > lcvcam::kMaxHeight || (width & 1) || (height & 1)) return false;
    if (width != width_ || height != height_) {
        const size_t bytes = static_cast<size_t>(width) * height * 3 / 2;
        try {
            frame_.assign(bytes, 0);
            scratch_.assign(bytes, 0);
        } catch (const std::bad_alloc&) {
            width_ = height_ = 0;
            return false;
        }
        width_ = width;
        height_ = height;
        has_frame_ = false; // never show a frame of the previous size
    }
    if (!EnsurePlaceholder()) return false;
    active_ = active;
    if (consumer_.IsOpen()) consumer_.SetRequest(width_, height_, active_);
    return true;
}

void FrameProvider::SetActive(bool active) {
    active_ = active;
    if (!active) has_frame_ = false; // a restart must not resume with a stale frame
    if (consumer_.IsOpen()) consumer_.SetRequest(width_, height_, active_);
}

bool FrameProvider::EnsurePlaceholder() {
    if (placeholder_w_ == width_ && placeholder_h_ == height_ && !placeholder_.empty()) return true;
    if (!RenderPlaceholderNv12(width_, height_, placeholder_)) return false;
    placeholder_w_ = width_;
    placeholder_h_ = height_;
    return true;
}

bool FrameProvider::Next(TickImage* out) {
    if (!out || width_ == 0 || placeholder_.empty()) return false;
    const int64_t now = lcvcam::Now100ns();
    if (!consumer_.IsOpen() && now - last_open_attempt_ >= kReopenInterval100ns) Open(channel_);
    bool alive = false;
    if (consumer_.IsOpen()) {
        consumer_.Heartbeat();
        lcvcam::SlotHeader meta{};
        const HRESULT hr = consumer_.ReadLatest(scratch_.data(), width_, height_, kProducerStale100ns, &last_seq_, &alive, &meta);
        if (hr == S_OK) {
            std::swap(frame_, scratch_);
            has_frame_ = true;
            last_frame_time_ = now;
            frame_sequence_ = meta.frame_sequence;
            capture_100ns_ = meta.capture_100ns;
            out->nv12 = frame_.data();
            out->kind = kSampleNewFrame;
            out->frame_sequence = frame_sequence_;
            out->capture_100ns = capture_100ns_;
            return true;
        }
    }
    if (alive && has_frame_ && now - last_frame_time_ <= kFrameStale100ns) {
        out->nv12 = frame_.data();
        out->kind = kSampleRepeat;
        out->frame_sequence = frame_sequence_;
        out->capture_100ns = capture_100ns_;
        return true;
    }
    has_frame_ = false; // drop the old image: it must not reappear after the placeholder
    out->nv12 = placeholder_.data();
    out->kind = kSamplePlaceholder;
    out->frame_sequence = 0;
    out->capture_100ns = 0;
    return true;
}

} // namespace lcmvcam
