// LanCamera native media API (C ABI). Copyright (c) 2026 KotorinChunChun. MIT License.
//
// This header is the single contract between LanCamera.Media.dll and its callers
// (C# P/Invoke in LanCamera.Runtime, native tests). Rules:
//  * All functions return lcm_result (an HRESULT): >= 0 success, < 0 failure.
//    S_FALSE (1) means "succeeded, nothing to do / no consumer / no output yet".
//  * Every object is created by lcm_*_create/open and must be released by its
//    matching lcm_*_close. close() is synchronous: after it returns, no callback
//    for that object is running or will run again.
//  * Callbacks run on internal worker threads, never on the caller's thread.
//    A callback must return quickly; it must not call close() on the object that
//    invoked it.
//  * lcm_frame is a reference-counted NV12 image in system memory. A frame passed
//    to a callback is only borrowed for the duration of the callback: call
//    lcm_frame_addref() to keep it, and lcm_frame_release() when done.
//  * Frames carry provenance flags (LCM_FRAME_FLAG_*). Flags DECODED and COMPOSITED
//    are sticky: any frame derived from such a frame (scaled, copied) keeps them.
//    The encoder refuses frames carrying them unless LCM_ENC_FLAG_ALLOW_DERIVED is
//    set (never set in product send paths). This is a defence-in-depth layer of the
//    signal-loop prevention; the primary rule is enforced in C#.
//  * Timestamps are in 100 ns units of a single monotonic clock shared by all
//    processes on this PC: lcm_clock_now_100ns() (QueryPerformanceCounter based).
//  * Thread-safety: an individual object is NOT safe for concurrent calls from
//    several threads unless stated. Different objects are independent.
#pragma once
#include <stdint.h>
#include <wchar.h>

#ifdef __cplusplus
#define LCM_EXTERN_C extern "C"
#else
#define LCM_EXTERN_C
#endif

#ifdef LCM_BUILDING_DLL
#define LCM_API LCM_EXTERN_C __declspec(dllexport)
#else
#define LCM_API LCM_EXTERN_C __declspec(dllimport)
#endif
#define LCM_CALL __cdecl

typedef int32_t lcm_result;

typedef struct lcm_capture lcm_capture;
typedef struct lcm_encoder lcm_encoder;
typedef struct lcm_decoder lcm_decoder;
typedef struct lcm_compositor lcm_compositor;
typedef struct lcm_vcam_writer lcm_vcam_writer;
typedef struct lcm_vcam_reader lcm_vcam_reader;

#define LCM_API_VERSION 1

// fourcc helper: LCM_FOURCC('N','V','1','2')
#define LCM_FOURCC(a, b, c, d) ((uint32_t)(uint8_t)(a) | ((uint32_t)(uint8_t)(b) << 8) | ((uint32_t)(uint8_t)(c) << 16) | ((uint32_t)(uint8_t)(d) << 24))
#define LCM_FOURCC_NV12 LCM_FOURCC('N', 'V', '1', '2')

// ---------------------------------------------------------------------------
// Library / clock
// ---------------------------------------------------------------------------
// Must be called once per process before any other function (idempotent,
// ref-counted with lcm_shutdown). Initialises COM (MTA on internal threads only)
// and Media Foundation.
LCM_API lcm_result LCM_CALL lcm_initialize(int32_t api_version);
LCM_API void LCM_CALL lcm_shutdown(void);
LCM_API int64_t LCM_CALL lcm_clock_now_100ns(void);
// Writes a UTF-16 description of the last error on the calling thread (may be empty).
LCM_API void LCM_CALL lcm_last_error_message(wchar_t* buffer, int32_t capacity);

// ---------------------------------------------------------------------------
// Frames (NV12, system memory, ref-counted)
// ---------------------------------------------------------------------------
#define LCM_FRAME_FLAG_PHYSICAL_CAPTURE 0x0001u // produced by a physical camera capture
#define LCM_FRAME_FLAG_TEST_PATTERN     0x0002u // produced by the test pattern generator
#define LCM_FRAME_FLAG_SCREEN_CAPTURE   0x0004u // user-selected Windows capture surface
#define LCM_FRAME_FLAG_DECODED          0x0010u // sticky: decoded from network
#define LCM_FRAME_FLAG_COMPOSITED       0x0020u // sticky: output of the compositor
#define LCM_FRAME_FLAG_PLACEHOLDER      0x0040u // "接続待ち" substitute image
#define LCM_FRAME_FLAG_UPSCALED_SOURCE  0x0100u // capture delivered a lower resolution than requested
#define LCM_FRAME_STICKY_MASK (LCM_FRAME_FLAG_DECODED | LCM_FRAME_FLAG_COMPOSITED)

typedef struct lcm_frame lcm_frame;

typedef struct lcm_frame_info {
    int32_t width;            // pixels, even
    int32_t height;           // pixels, even
    int32_t stride;           // bytes per row of Y and of UV plane (>= width, multiple of 64)
    uint32_t fourcc;          // LCM_FOURCC_NV12
    uint8_t* y;               // Y plane, height rows
    uint8_t* uv;              // interleaved UV plane, height/2 rows
    int64_t capture_100ns;    // time the image was captured/generated (lcm clock)
    int64_t sequence;         // per-source frame counter
    uint64_t origin_id;       // opaque provenance id chosen by the producer
    uint32_t flags;           // LCM_FRAME_FLAG_*
    int32_t reserved;
} lcm_frame_info;

// Allocates a black frame. width/height must be even, 2..8192.
LCM_API lcm_result LCM_CALL lcm_frame_alloc(int32_t width, int32_t height, lcm_frame** out_frame);
LCM_API void LCM_CALL lcm_frame_addref(lcm_frame* frame);
LCM_API void LCM_CALL lcm_frame_release(lcm_frame* frame);
LCM_API lcm_result LCM_CALL lcm_frame_get_info(const lcm_frame* frame, lcm_frame_info* out_info);
// Sets metadata. Sticky flags already present are kept (cannot be cleared).
LCM_API lcm_result LCM_CALL lcm_frame_set_meta(lcm_frame* frame, int64_t capture_100ns, int64_t sequence, uint64_t origin_id, uint32_t flags);
// Copies BGRA (top-down) into a newly allocated frame (BT.709 limited range). For tests/UI.
LCM_API lcm_result LCM_CALL lcm_frame_from_bgra(const uint8_t* bgra, int32_t stride, int32_t width, int32_t height, lcm_frame** out_frame);
// Converts a frame to BGRA (BT.709 limited range, scaled to dst size with bilinear filter).
LCM_API lcm_result LCM_CALL lcm_frame_to_bgra(const lcm_frame* frame, uint8_t* dst, int32_t dst_stride, int32_t dst_width, int32_t dst_height);
typedef struct lcm_rect_f { float x, y, w, h; } lcm_rect_f; // normalised 0..1 source coordinates
// The same for a part of the frame.
LCM_API lcm_result LCM_CALL lcm_frame_region_to_bgra(const lcm_frame* frame, const lcm_rect_f* region, uint8_t* dst, int32_t dst_stride, int32_t dst_width, int32_t dst_height);

// JPEG for the browser page. The encoders write into the caller's buffer and fail when it is too small.
LCM_API lcm_result LCM_CALL lcm_jpeg_from_bgra(const uint8_t* bgra, int32_t stride, int32_t width, int32_t height, int32_t quality, uint8_t* dst, int32_t capacity, int32_t* out_size);
LCM_API lcm_result LCM_CALL lcm_jpeg_from_frame(const lcm_frame* frame, int32_t width, int32_t height, int32_t quality, uint8_t* dst, int32_t capacity, int32_t* out_size);
// Decodes a JPEG received from a browser (at most 1920 on each side). The frame carries LCM_FRAME_FLAG_DECODED.
LCM_API lcm_result LCM_CALL lcm_frame_from_jpeg(const uint8_t* data, int32_t size, lcm_frame** out_frame);

// ---------------------------------------------------------------------------
// Scaler / cropper (GPU via D3D11 video processor, CPU fallback)
// ---------------------------------------------------------------------------
typedef struct lcm_scaler lcm_scaler;

#define LCM_SCALER_FLAG_FORCE_CPU 0x1u
LCM_API lcm_result LCM_CALL lcm_scaler_create(uint32_t flags, lcm_scaler** out_scaler);
// Scales/crops src (crop = NULL means full frame) into a new frame of dst size.
// Metadata (capture time, sequence, origin, flags incl. sticky) is copied.
LCM_API lcm_result LCM_CALL lcm_scaler_process(lcm_scaler* scaler, const lcm_frame* src, const lcm_rect_f* crop, int32_t dst_width, int32_t dst_height, lcm_frame** out_frame);
// 1 if the GPU path is active, 0 if CPU fallback.
LCM_API int32_t LCM_CALL lcm_scaler_is_gpu(lcm_scaler* scaler);
LCM_API void LCM_CALL lcm_scaler_close(lcm_scaler* scaler);

// ---------------------------------------------------------------------------
// Capture devices (Media Foundation, UVC)
// ---------------------------------------------------------------------------
#define LCM_DEVICE_KIND_PHYSICAL      0 // USB/PCI camera with a hardware bus path
#define LCM_DEVICE_KIND_VIRTUAL       1 // software/virtual camera (any vendor)
#define LCM_DEVICE_KIND_LANCAMERA     2 // LanCamera's own virtual camera
#define LCM_DEVICE_KIND_REDIRECTED    3 // RDP / remote redirected camera
#define LCM_DEVICE_KIND_UNKNOWN       4

typedef struct lcm_device_info {
    wchar_t id[512];          // MF symbolic link (stable identifier)
    wchar_t name[256];        // friendly name
    wchar_t hardware_key[256];// bus instance path derived from id (e.g. "usb#vid_1e4e&pid_0103&mi_00#6&261061c2&0&0000"), lower-case
    int32_t kind;             // LCM_DEVICE_KIND_*
    int32_t reserved;
} lcm_device_info;

typedef struct lcm_format {
    int32_t index;            // stream media type index, pass to lcm_capture_config
    uint32_t subtype;         // fourcc of the native subtype (NV12, YUY2, MJPG, ...)
    int32_t width;
    int32_t height;
    int32_t fps_num;
    int32_t fps_den;
} lcm_format;

// count receives the number of devices (may exceed capacity; then only capacity are written).
LCM_API lcm_result LCM_CALL lcm_device_enumerate(lcm_device_info* items, int32_t capacity, int32_t* count);
LCM_API lcm_result LCM_CALL lcm_device_formats(const wchar_t* device_id, lcm_format* items, int32_t capacity, int32_t* count);

typedef void(LCM_CALL* lcm_frame_callback)(void* user, lcm_frame* frame);

#define LCM_CAPTURE_STATE_STARTING    0
#define LCM_CAPTURE_STATE_RUNNING     1
#define LCM_CAPTURE_STATE_IN_USE      2 // device used by another application (retrying)
#define LCM_CAPTURE_STATE_ACCESS_DENIED 3 // camera privacy setting / permission
#define LCM_CAPTURE_STATE_REMOVED     4 // device unplugged (retrying until reattached)
#define LCM_CAPTURE_STATE_FAILED      5 // other error (retrying with back-off)
#define LCM_CAPTURE_STATE_STOPPED     6
typedef void(LCM_CALL* lcm_status_callback)(void* user, int32_t state, lcm_result hr);

// Why the capture format was chosen (lcm_capture_stats.format_reason).
#define LCM_FORMAT_REASON_NONE             0 // no usable format
#define LCM_FORMAT_REASON_EXPLICIT         1 // format_index given by the caller
#define LCM_FORMAT_REASON_UHD              2 // 3840x2160 at >= 29.97 fps
#define LCM_FORMAT_REASON_FHD_NO_UHD       3 // 1920x1080 at >= 29.97 fps, no 4K offered
#define LCM_FORMAT_REASON_FHD_UHD_LOW_RATE 4 // 1920x1080 at >= 29.97 fps, 4K offered only below 29.97 fps (uhd_best_fps)
#define LCM_FORMAT_REASON_FALLBACK         5 // neither 4K30 nor 1080p30: best remaining (full rate, area, rate)

typedef struct lcm_capture_config {
    int32_t format_index;     // from lcm_device_formats; -1 = automatic (3840x2160@30, then 1920x1080@30, then best remaining; see format_reason)
    int32_t reserved0;
    uint64_t origin_id;       // copied into every frame's origin_id
    uint32_t flags;           // reserved, 0
    int32_t reserved1;
} lcm_capture_config;

typedef struct lcm_capture_stats {
    int32_t state;            // LCM_CAPTURE_STATE_*
    uint32_t native_subtype;  // subtype actually delivered by the device
    int32_t width, height;    // size actually delivered (after decode)
    int32_t fps_num, fps_den; // negotiated rate
    double measured_fps;      // over the last ~2 s
    int64_t frames_delivered;
    int64_t frames_dropped;   // samples with gaps / errors
    int32_t hw_decode;        // 1 if MJPEG decode was hardware accelerated (best effort detection)
    int32_t restarts;         // number of automatic re-opens
    // Format choice of the current session (filled when the device format is chosen).
    int32_t chosen_width, chosen_height; // format requested from the device (width/height above are what arrives)
    int32_t format_count;     // candidate formats offered by the device
    int32_t format_reason;    // LCM_FORMAT_REASON_*
    double uhd_best_fps;      // best 3840x2160 rate offered (0 = none)
    double fhd_best_fps;      // best 1920x1080 rate offered (0 = none)
} lcm_capture_stats;

// Opens and starts capturing. Frames are NV12 with LCM_FRAME_FLAG_PHYSICAL_CAPTURE.
// The capture never silently switches to another device: if the device disappears
// it reports REMOVED and re-opens only the same device id when it returns.
LCM_API lcm_result LCM_CALL lcm_capture_open(const wchar_t* device_id, const lcm_capture_config* config,
    lcm_frame_callback on_frame, lcm_status_callback on_status, void* user, struct lcm_capture** out_capture);
LCM_API lcm_result LCM_CALL lcm_capture_get_stats(struct lcm_capture* capture, lcm_capture_stats* out_stats);
// Candidate formats the device offered in the current (or last) session; count may exceed capacity.
LCM_API lcm_result LCM_CALL lcm_capture_get_formats(struct lcm_capture* capture, lcm_format* items, int32_t capacity, int32_t* count);
// Move a running physical camera by one device step. Axis 0/1/2 = pan/tilt/zoom.
LCM_API lcm_result LCM_CALL lcm_capture_move(struct lcm_capture* capture, int32_t axis, int32_t step);
LCM_API void LCM_CALL lcm_capture_close(struct lcm_capture* capture);

// ---------------------------------------------------------------------------
// Test pattern generator and measurement barcode
// ---------------------------------------------------------------------------
// The pattern contains: an 8x8-cell binary barcode in the top-left (frame sequence,
// capture time low 48 bits, source tag) robust against H.264 at >= 1 Mbps and
// against scaling down to 320x180, colour bars, a fine-text / line-pair area,
// a moving object, the label text and the frame number as text.
typedef struct lcm_testsrc lcm_testsrc;
typedef struct lcm_testsrc_config {
    int32_t width, height;    // even
    int32_t fps_num, fps_den;
    uint32_t source_tag;      // 16-bit value embedded in the barcode (identifies the source in loop tests)
    uint32_t flags;           // reserved
    uint64_t origin_id;
    wchar_t label[64];        // drawn on the image
} lcm_testsrc_config;

LCM_API lcm_result LCM_CALL lcm_testsrc_create(const lcm_testsrc_config* config, lcm_frame_callback on_frame, void* user, lcm_testsrc** out_src);
// Starts the paced generator thread (frames at fps, capture_100ns = generation time).
LCM_API lcm_result LCM_CALL lcm_testsrc_start(lcm_testsrc* src);
LCM_API lcm_result LCM_CALL lcm_testsrc_stop(lcm_testsrc* src);
// Renders one frame synchronously (no thread). capture_100ns = now.
LCM_API lcm_result LCM_CALL lcm_testsrc_render(lcm_testsrc* src, int64_t sequence, lcm_frame** out_frame);
LCM_API void LCM_CALL lcm_testsrc_close(lcm_testsrc* src);

typedef struct lcm_meter_result {
    int32_t valid;            // 1 if a barcode with correct checksum was found
    uint32_t source_tag;
    int64_t sequence;
    int64_t capture_100ns;    // reconstructed full timestamp (uses lcm clock now to restore high bits)
} lcm_meter_result;
// Reads the barcode. region = normalised rect of the frame where the test image
// is expected (NULL = whole frame). Works when the test image was scaled into a
// sub-rectangle (e.g. a split-screen layer) if region points at that layer.
LCM_API lcm_result LCM_CALL lcm_meter_read(const lcm_frame* frame, const lcm_rect_f* region, lcm_meter_result* out_result);

// ---------------------------------------------------------------------------
// H.264 encoder (Media Foundation MFT; hardware preferred, software fallback)
// ---------------------------------------------------------------------------
#define LCM_ENC_FLAG_PREFER_HW      0x1u
#define LCM_ENC_FLAG_REQUIRE_HW     0x2u
#define LCM_ENC_FLAG_FORCE_SW       0x4u
#define LCM_ENC_FLAG_ALLOW_DERIVED  0x100u // tests only: accept DECODED/COMPOSITED frames

#define LCM_PACKET_FLAG_KEYFRAME    0x1u

typedef struct lcm_encoder_config {
    int32_t width, height;    // input frames must match exactly
    int32_t fps_num, fps_den;
    int32_t bitrate_kbps;     // CBR target
    int32_t gop_frames;       // IDR interval (0 = 2 s)
    uint32_t flags;           // LCM_ENC_FLAG_*
    int32_t reserved;
} lcm_encoder_config;

// Called with one complete access unit (Annex-B, includes SPS/PPS before each IDR).
typedef void(LCM_CALL* lcm_packet_callback)(void* user, const uint8_t* data, int32_t size,
    int64_t capture_100ns, int64_t sequence, uint32_t packet_flags);

typedef struct lcm_codec_info {
    int32_t is_hardware;
    int32_t reserved;
    wchar_t name[128];        // MFT friendly name
} lcm_codec_info;

LCM_API lcm_result LCM_CALL lcm_encoder_create(const lcm_encoder_config* config, lcm_packet_callback on_packet, void* user, struct lcm_encoder** out_encoder);
// Encodes a frame. force_keyframe != 0 requests an IDR. Low-latency: no B-frames,
// output for frame N is delivered before encode of frame N+1 returns, when the MFT allows.
// Returns E_ACCESSDENIED for frames with sticky flags (see top of file).
LCM_API lcm_result LCM_CALL lcm_encoder_encode(struct lcm_encoder* encoder, const lcm_frame* frame, int32_t force_keyframe);
LCM_API lcm_result LCM_CALL lcm_encoder_set_bitrate(struct lcm_encoder* encoder, int32_t bitrate_kbps);
LCM_API lcm_result LCM_CALL lcm_encoder_get_info(struct lcm_encoder* encoder, lcm_codec_info* out_info);
LCM_API void LCM_CALL lcm_encoder_close(struct lcm_encoder* encoder);

// ---------------------------------------------------------------------------
// H.264 decoder
// ---------------------------------------------------------------------------
#define LCM_DEC_FLAG_PREFER_HW 0x1u
#define LCM_DEC_FLAG_FORCE_SW  0x4u
// Output frames have LCM_FRAME_FLAG_DECODED, capture_100ns/sequence copied from the input.
LCM_API lcm_result LCM_CALL lcm_decoder_create(uint32_t flags, uint64_t origin_id, lcm_frame_callback on_frame, void* user, struct lcm_decoder** out_decoder);
// Feeds one access unit. Returns S_OK when accepted. After a decode error the
// decoder drops input until the next IDR and returns MF_E_TRANSFORM_NEED_MORE_INPUT
// style S_FALSE; the caller should then request a keyframe.
LCM_API lcm_result LCM_CALL lcm_decoder_decode(struct lcm_decoder* decoder, const uint8_t* data, int32_t size, int64_t capture_100ns, int64_t sequence);
// 1 if the decoder is waiting for an IDR (after error / start).
LCM_API int32_t LCM_CALL lcm_decoder_needs_keyframe(struct lcm_decoder* decoder);
LCM_API lcm_result LCM_CALL lcm_decoder_get_info(struct lcm_decoder* decoder, lcm_codec_info* out_info);
LCM_API void LCM_CALL lcm_decoder_close(struct lcm_decoder* decoder);

// ---------------------------------------------------------------------------
// Compositor (Direct3D 11, GPU; WARP fallback)
// ---------------------------------------------------------------------------
#define LCM_MAX_LAYERS 17 // 16 cameras and one overlay
#define LCM_MAX_INPUT_SLOTS 32

typedef struct lcm_color_adjust {
    float brightness;         // -1..1, 0 = none (added to luma)
    float contrast;           // 0..2, 1 = none
    float saturation;         // 0..2, 1 = none
    float hue_degrees;        // -180..180, 0 = none
    float gamma;              // 0.2..5, 1 = none
    float reserved[3];
} lcm_color_adjust;

#define LCM_LAYER_FLAG_BORDER 0x1u // draw a thin border (for picture-in-picture)

typedef struct lcm_layer {
    int32_t input_slot;       // 0..LCM_MAX_INPUT_SLOTS-1
    uint32_t flags;
    lcm_rect_f source;        // normalised crop of the input (digital PTZ); {0,0,1,1} = full
    lcm_rect_f dest;          // normalised destination in the output
    float opacity;            // 0..1
    float reserved;
    lcm_color_adjust adjust;
} lcm_layer;

typedef struct lcm_scene_desc {
    int32_t layer_count;      // 0..LCM_MAX_LAYERS, drawn in array order (index 0 = bottom)
    uint32_t background_bgra; // e.g. 0xFF000000
    lcm_layer layers[LCM_MAX_LAYERS];
} lcm_scene_desc;

typedef struct lcm_compositor_info {
    int32_t is_hardware;      // 0 = WARP
    int32_t reserved;
    wchar_t adapter[128];
    double last_render_ms;    // GPU+readback time of the last render call
} lcm_compositor_info;

#define LCM_COMPOSITOR_FORCE_WARP 1u
LCM_API lcm_result LCM_CALL lcm_compositor_create(uint32_t flags, struct lcm_compositor** out_compositor);
// Sets / replaces the current image of an input slot. frame = NULL marks the
// slot as missing: layers using it are drawn as the "接続待ち" placeholder.
// The compositor uploads each distinct frame only once and keeps a reference
// until replaced. Thread-safe with respect to render calls on another thread.
LCM_API lcm_result LCM_CALL lcm_compositor_set_input(struct lcm_compositor* compositor, int32_t slot, lcm_frame* frame);
// Renders scene a, or a crossfade a->b with mix in [0,1] (b may be NULL when mix==0),
// into a new NV12 frame (flags COMPOSITED). capture_100ns of the output = the
// oldest capture time among the visible input frames (for latency measurement);
// sequence = render counter.
LCM_API lcm_result LCM_CALL lcm_compositor_render_nv12(struct lcm_compositor* compositor, const lcm_scene_desc* a,
    const lcm_scene_desc* b, float mix, int32_t width, int32_t height, lcm_frame** out_frame);
// Same, into a caller-provided BGRA buffer (for UI monitors).
LCM_API lcm_result LCM_CALL lcm_compositor_render_bgra(struct lcm_compositor* compositor, const lcm_scene_desc* a,
    const lcm_scene_desc* b, float mix, int32_t width, int32_t height, uint8_t* dst, int32_t dst_stride);
LCM_API lcm_result LCM_CALL lcm_compositor_get_info(struct lcm_compositor* compositor, lcm_compositor_info* out_info);
LCM_API void LCM_CALL lcm_compositor_close(struct lcm_compositor* compositor);

// ---------------------------------------------------------------------------
// Virtual camera frame channel (producer side) and inspector (consumer side)
// See lancamera_vcam_shm.h for the shared-memory protocol.
// ---------------------------------------------------------------------------
// channel: L"LanCamera" for the real virtual camera; test inspectors use other names.
LCM_API lcm_result LCM_CALL lcm_vcam_writer_create(const wchar_t* channel, struct lcm_vcam_writer** out_writer);
// Returns S_OK when written, S_FALSE when no consumer has created the channel yet.
// The frame must be NV12; if its size differs from the consumer's requested size
// the writer scales it (CPU) — callers should render at the requested size.
LCM_API lcm_result LCM_CALL lcm_vcam_writer_write(struct lcm_vcam_writer* writer, const lcm_frame* frame);
// Consumer's negotiated size (0 when unknown) and whether a consumer is attached and streaming.
LCM_API lcm_result LCM_CALL lcm_vcam_writer_get_request(struct lcm_vcam_writer* writer, int32_t* width, int32_t* height, int32_t* consumer_active);
// 1 while another live process owns the channel as writer (one writer per channel); this writer then writes nothing.
LCM_API int32_t LCM_CALL lcm_vcam_writer_owner_busy(struct lcm_vcam_writer* writer);
LCM_API void LCM_CALL lcm_vcam_writer_close(struct lcm_vcam_writer* writer);

// Inspector (test consumer). Creates the channel in the Local\ namespace.
LCM_API lcm_result LCM_CALL lcm_vcam_reader_create(const wchar_t* channel, int32_t width, int32_t height, struct lcm_vcam_reader** out_reader);
// Returns the newest frame if it is newer than the previous call (S_OK), or S_FALSE.
// stale_after_ms: if the producer heartbeat is older, returns S_FALSE and *producer_alive = 0.
LCM_API lcm_result LCM_CALL lcm_vcam_reader_read(struct lcm_vcam_reader* reader, int32_t stale_after_ms, int32_t* producer_alive, lcm_frame** out_frame);
LCM_API int64_t LCM_CALL lcm_vcam_reader_sequence(const struct lcm_vcam_reader* reader);
LCM_API void LCM_CALL lcm_vcam_reader_close(struct lcm_vcam_reader* reader);

// ---------------------------------------------------------------------------
// Virtual camera registration (MFCreateVirtualCamera, Windows 11).
// Requires LanCamera.VirtualCamera.dll registered as a machine-wide COM server
// (installer / tools/Register-VirtualCamera.ps1, needs elevation once).
// ---------------------------------------------------------------------------
#define LCM_VCAM_LIFETIME_SESSION 0  // exists while the returned handle is open
#define LCM_VCAM_LIFETIME_SYSTEM  1  // persists until lcm_virtual_camera_remove_system
#define LCM_VCAM_ACCESS_CURRENT_USER 0
#define LCM_VCAM_ACCESS_ALL_USERS    1 // needs elevation
typedef struct lcm_virtual_camera lcm_virtual_camera;
// 1 if the media source CLSID is registered for the Frame Server (HKLM), else 0.
LCM_API int32_t LCM_CALL lcm_virtual_camera_source_registered(void);
// Creates (or opens) and starts the virtual camera.
LCM_API lcm_result LCM_CALL lcm_virtual_camera_create(const wchar_t* friendly_name, int32_t lifetime, int32_t access, lcm_virtual_camera** out_camera);
// Stops; a SESSION camera disappears, a SYSTEM camera stays registered.
LCM_API void LCM_CALL lcm_virtual_camera_close(lcm_virtual_camera* camera);
// Removes a SYSTEM-lifetime camera previously created with the same name/access.
LCM_API lcm_result LCM_CALL lcm_virtual_camera_remove_system(const wchar_t* friendly_name, int32_t access);
