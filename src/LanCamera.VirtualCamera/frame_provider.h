// LanCamera virtual camera: picks the image for each output tick. Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Reads the newest producer frame from the shared-memory channel (vcam_shm.h) and
// decides, per 30 fps tick, between: the new frame, a repeat of the previous frame,
// or the "接続待ち" placeholder. Never keeps an old image once the producer is gone:
//  * producer heartbeat older than kProducerStale100ns  -> placeholder, last frame dropped
//  * producer alive but no new valid frame for kFrameStale100ns -> placeholder
// Not thread-safe: used by the stream's delivery thread; configuration calls are
// serialised by the stream.
#pragma once
#include "vcam_diag.h"
#include "vcam_shm.h"
#include <cstdint>
#include <string>
#include <vector>

namespace lcmvcam {

struct TickImage {
    const uint8_t* nv12 = nullptr; // tightly packed NV12 of the configured size
    SampleKind kind = kSamplePlaceholder;
    int64_t frame_sequence = 0;
    int64_t capture_100ns = 0;
};

class FrameProvider {
public:
    FrameProvider() = default;
    FrameProvider(const FrameProvider&) = delete;
    FrameProvider& operator=(const FrameProvider&) = delete;

    // Creates the shared-memory section (Global\ when privileged, else Local\).
    // Failure is not fatal: Next() then always returns the placeholder and retries.
    void Open(const std::wstring& channel);
    void Close();
    bool IsOpen() const { return consumer_.IsOpen(); }
    bool IsGlobal() const { return consumer_.IsGlobal(); }

    // Sets the negotiated output size and tells the producer (requested size, active).
    // Returns false for an unsupported size or OOM.
    bool Configure(int32_t width, int32_t height, bool active);
    void SetActive(bool active);

    // Produces the image for the current tick. Valid until the next call.
    bool Next(TickImage* out);

    // Keeps the consumer heartbeat fresh while no samples are requested.
    void Heartbeat() { consumer_.Heartbeat(); }

private:
    bool EnsurePlaceholder();

    lcvcam::Consumer consumer_;
    std::wstring channel_;
    int64_t last_open_attempt_ = 0;
    int32_t width_ = 0;
    int32_t height_ = 0;
    bool active_ = false;
    std::vector<uint8_t> frame_;       // last accepted producer frame
    std::vector<uint8_t> scratch_;     // read target (a torn read must not corrupt frame_)
    std::vector<uint8_t> placeholder_; // cached placeholder of the current size
    int32_t placeholder_w_ = 0;
    int32_t placeholder_h_ = 0;
    bool has_frame_ = false;
    int64_t last_seq_ = 0;
    int64_t last_frame_time_ = 0;
    int64_t frame_sequence_ = 0;
    int64_t capture_100ns_ = 0;
};

} // namespace lcmvcam
