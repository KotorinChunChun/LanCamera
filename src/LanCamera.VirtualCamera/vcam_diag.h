// LanCamera virtual camera: private diagnostics interface and test-only exports.
// Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Shared between LanCamera.VirtualCamera.dll and its in-process tests. Nothing in
// here is used by the Frame Server; the private interface/attributes are ignored by
// Media Foundation clients.
#pragma once
#include <windows.h>
#include <unknwn.h>
#include <stdint.h>

namespace lcmvcam {

// Output timing contract.
constexpr int64_t kFrameDuration100ns = 333333;     // 30 fps
constexpr int64_t kProducerStale100ns = 5'000'000;  // producer heartbeat older than 500 ms => "接続待ち"
constexpr int64_t kFrameStale100ns = 10'000'000;    // no new valid frame for 1 s (producer alive) => "接続待ち"

// Kind of image carried by a sample (LCM_VCAM_SAMPLE_KIND).
enum SampleKind : uint32_t {
    kSamplePlaceholder = 0, // "LanCamera 接続待ち" image
    kSampleNewFrame = 1,    // a producer frame not delivered before
    kSampleRepeat = 2,      // the previous producer frame repeated (no new frame at this tick)
};

struct Stats {
    uint64_t delivered;          // samples sent (MEMediaSample)
    uint64_t new_frames;         // samples carrying a new producer frame
    uint64_t repeats;            // samples repeating the previous producer frame
    uint64_t placeholders;       // samples carrying the "接続待ち" image
    uint64_t skipped_ticks;      // 30 fps ticks passed without a pending request (consumer late)
    uint64_t allocator_fallbacks;// samples allocated with MFCreateSample because the allocator was empty / failed
    uint64_t requests;           // RequestSample calls accepted
    int32_t width;               // negotiated output size
    int32_t height;
    int32_t shm_open;            // 1 if the shared-memory section exists
    int32_t shm_global;          // 1 if it lives in Global\ (Frame Server), 0 for Local\ (tests)
    int32_t uses_provided_allocator; // 1 if samples come from the allocator given via IMFSampleAllocatorControl
    int32_t last_error;          // HRESULT of the last failed sample creation (0 = none)
};

} // namespace lcmvcam

// Private diagnostics interface, QueryInterface-able from the media source.
MIDL_INTERFACE("B7E3D1F4-6A2C-4E58-9F0B-3C1D2E4A5B60")
ILcmVcamDiagnostics : public IUnknown {
public:
    virtual HRESULT STDMETHODCALLTYPE GetStats(lcmvcam::Stats* out) = 0;
};

// Sample attributes (UINT32 / UINT64) attached to every sample for diagnostics.
// {5A1E0C3B-7D24-4F6A-8B19-0E2C4D6F8A01}
static const GUID LCM_VCAM_SAMPLE_KIND = {0x5a1e0c3b, 0x7d24, 0x4f6a, {0x8b, 0x19, 0x0e, 0x2c, 0x4d, 0x6f, 0x8a, 0x01}};
// Producer frame_sequence (UINT64) of the frame in the sample (0 for placeholder).
// {5A1E0C3B-7D24-4F6A-8B19-0E2C4D6F8A02}
static const GUID LCM_VCAM_SAMPLE_FRAME_SEQUENCE = {0x5a1e0c3b, 0x7d24, 0x4f6a, {0x8b, 0x19, 0x0e, 0x2c, 0x4d, 0x6f, 0x8a, 0x02}};
// Producer capture_100ns (UINT64, lcm clock = QPC based) of the frame (0 for placeholder).
// {5A1E0C3B-7D24-4F6A-8B19-0E2C4D6F8A03}
static const GUID LCM_VCAM_SAMPLE_CAPTURE_100NS = {0x5a1e0c3b, 0x7d24, 0x4f6a, {0x8b, 0x19, 0x0e, 0x2c, 0x4d, 0x6f, 0x8a, 0x03}};

// Test-only exports (in-process tests; never called by the Frame Server).
// Overrides the shared-memory channel used by media sources created afterwards
// (nullptr restores LCM_VCAM_CHANNEL). Returns E_INVALIDARG for an invalid name.
typedef HRESULT(STDAPICALLTYPE* PFN_LcmVcamSetChannelForTest)(const wchar_t* channel);
// Registers / unregisters the CLSID under HKCU\Software\Classes (visible only to
// CoCreateInstance in this user's processes, NOT to the Frame Server).
typedef HRESULT(STDAPICALLTYPE* PFN_LcmVcamRegisterForCurrentUserTest)();
typedef HRESULT(STDAPICALLTYPE* PFN_LcmVcamUnregisterForCurrentUserTest)();
