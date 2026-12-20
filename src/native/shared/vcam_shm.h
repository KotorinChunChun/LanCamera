// LanCamera virtual camera shared-memory channel. Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Protocol between the producer (LanCamera app, writes the program output) and the
// consumer (the virtual camera media source running inside the Windows Camera
// Frame Server service, or a test inspector).
//
// Ownership / security:
//  * The CONSUMER creates the section and the event. The Frame Server runs as
//    LocalService, which holds SeCreateGlobalPrivilege, so it creates the objects
//    in Global\ with a DACL granting SYSTEM and LocalService full access and the
//    creating logon SID read/write. A normal user cannot create Global\ objects, so the app never
//    creates the section itself (design: 一般ユーザーによるグローバル共有メモリの新規作成を前提にしない).
//  * A consumer without the privilege (test inspector, in-process tests) creates
//    the objects in Local\ (current session only).
//  * Product output uses Global\ only. Test channels use Local\ only.
//  * Every field read from shared memory is validated (sizes, stride, offsets)
//    before use; a malformed header is treated as "no frame".
//
// Concurrency: 3 slots, seqlock per slot. Writer fills slot (n % 3) with
// seq_begin = n, data, seq_end = n, then publishes latest = n. Reader copies the
// slot of `latest` and accepts it only if seq_begin == seq_end == latest before
// and after the copy.
#pragma once
#include <windows.h>
#include <stdint.h>

namespace lcvcam {

constexpr uint32_t kMagic = 0x4356434Cu; // 'LCVC'
constexpr uint32_t kVersion = 1;
constexpr uint32_t kSlotCount = 3;
constexpr int32_t kMaxWidth = 1920;
constexpr int32_t kMaxHeight = 1088;
constexpr uint32_t kMaxFrameBytes = static_cast<uint32_t>(kMaxWidth) * kMaxHeight * 3 / 2;

#pragma pack(push, 8)
struct SlotHeader {
    volatile int64_t seq_begin;
    volatile int64_t seq_end;
    int32_t width;
    int32_t height;
    int32_t stride;        // == width for shared memory frames (tightly packed NV12)
    uint32_t fourcc;
    int64_t capture_100ns;
    int64_t frame_sequence;
    uint64_t origin_id;
    uint32_t flags;
    uint32_t data_bytes;
    uint64_t data_offset;  // from start of the mapping
};

struct ChannelHeader {
    uint32_t magic;
    uint32_t version;
    uint32_t header_bytes;      // sizeof(ChannelHeader)
    uint32_t slot_count;        // kSlotCount
    uint32_t max_frame_bytes;   // kMaxFrameBytes
    uint32_t reserved0;
    // consumer -> producer
    volatile int32_t requested_width;
    volatile int32_t requested_height;
    volatile int32_t consumer_active;      // 1 while the camera stream is started
    volatile uint32_t consumer_pid;
    volatile int64_t consumer_heartbeat_100ns;
    // producer -> consumer
    volatile int64_t producer_heartbeat_100ns;
    volatile uint32_t producer_pid;
    uint32_t reserved1;
    volatile int64_t latest;               // last published sequence number (0 = none)
    SlotHeader slots[kSlotCount];
};
#pragma pack(pop)

constexpr uint64_t kDataOffset = (sizeof(ChannelHeader) + 4095) & ~uint64_t{4095};
constexpr uint64_t kMappingBytes = kDataOffset + uint64_t{kSlotCount} * ((kMaxFrameBytes + 4095) & ~uint64_t{4095});
inline uint64_t SlotDataOffset(uint32_t i) { return kDataOffset + uint64_t{i} * ((kMaxFrameBytes + 4095) & ~uint64_t{4095}); }

int64_t Now100ns();

// Builds "Global\LanCamera.VCam.<channel>.Map" etc. channel is limited to
// [A-Za-z0-9._-]{1,64}; returns false otherwise.
bool BuildObjectName(const wchar_t* channel, bool global, const wchar_t* suffix, wchar_t* out, size_t out_chars);

class Consumer {
public:
    Consumer() = default;
    ~Consumer();
    Consumer(const Consumer&) = delete;
    Consumer& operator=(const Consumer&) = delete;

    // Tries Global\ (with service DACL) unless local_only, then Local\.
    HRESULT Create(const wchar_t* channel, bool local_only);
    void Close();
    bool IsOpen() const { return header_ != nullptr; }
    bool IsGlobal() const { return global_; }
    void SetRequest(int32_t width, int32_t height, bool active);
    void Heartbeat();
    // Copies the newest frame into dst (NV12, tightly packed unless dst_stride is supplied).
    // Returns S_OK when a new, valid frame of exactly width x height was copied,
    // S_FALSE otherwise. producer_alive receives whether the producer heartbeat is
    // newer than stale_after_100ns. last_seq is in/out (pass 0 initially).
    HRESULT ReadLatest(uint8_t* dst, int32_t width, int32_t height, int64_t stale_after_100ns,
                       int64_t* last_seq, bool* producer_alive, SlotHeader* out_meta, int32_t dst_stride = 0);

private:
    HANDLE mapping_ = nullptr;
    ChannelHeader* header_ = nullptr;
    bool global_ = false;
};

class Producer {
public:
    Producer() = default;
    ~Producer();
    Producer(const Producer&) = delete;
    Producer& operator=(const Producer&) = delete;

    void SetChannel(const wchar_t* channel);
    // Opens the consumer's section if not open (rate-limited to once per 250 ms).
    // Returns S_OK if open, S_FALSE if no consumer section exists.
    HRESULT EnsureOpen();
    void Close();
    // Reads the consumer request. Returns false if not open.
    bool GetRequest(int32_t* width, int32_t* height, bool* active);
    // Writes a tightly packed or strided NV12 image. Size must be <= max.
    HRESULT Write(const uint8_t* y, const uint8_t* uv, int32_t stride, int32_t width, int32_t height,
                  int64_t capture_100ns, int64_t frame_sequence, uint64_t origin_id, uint32_t flags);
    void Heartbeat();
    // True while another live process owns the channel as writer (single writer per channel; review R3).
    bool owner_busy() const { return owner_busy_; }

private:
    wchar_t channel_[80] = {};
    HANDLE mapping_ = nullptr;
    ChannelHeader* header_ = nullptr;
    int64_t last_attempt_ = 0;
    int64_t next_seq_ = 0;
    bool owner_busy_ = false;
    bool OwnsHeader() const;
};

} // namespace lcvcam
