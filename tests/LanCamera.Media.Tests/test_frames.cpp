// Frame / conversion / vcam channel tests. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "test_framework.h"
#include "lancamera_media.h"
#include "vcam_shm.h"
#include <cmath>
#include <vector>

LCM_TEST("frame.alloc_refcount_meta") {
    lcm_frame* f = nullptr;
    LCM_CHECK_HR(lcm_frame_alloc(1920, 1080, &f));
    lcm_frame_info info{};
    LCM_CHECK_HR(lcm_frame_get_info(f, &info));
    LCM_CHECK(info.width == 1920 && info.height == 1080 && info.stride >= 1920 && info.stride % 64 == 0);
    LCM_CHECK(info.y[0] == 16 && info.uv[0] == 128);
    LCM_CHECK_HR(lcm_frame_set_meta(f, 123, 7, 99, LCM_FRAME_FLAG_DECODED));
    LCM_CHECK_HR(lcm_frame_set_meta(f, 124, 8, 99, LCM_FRAME_FLAG_PHYSICAL_CAPTURE));
    LCM_CHECK_HR(lcm_frame_get_info(f, &info));
    LCM_CHECK_MSG((info.flags & LCM_FRAME_FLAG_DECODED) != 0, "sticky flag must survive set_meta");
    lcm_frame_addref(f);
    lcm_frame_release(f);
    lcm_frame_release(f);
}

LCM_TEST("frame.invalid_sizes_rejected") {
    lcm_frame* f = nullptr;
    LCM_CHECK(FAILED(lcm_frame_alloc(1919, 1080, &f)) && f == nullptr);
    LCM_CHECK(FAILED(lcm_frame_alloc(0, 0, &f)));
    LCM_CHECK(FAILED(lcm_frame_alloc(9000, 100, &f)));
}

LCM_TEST("frame.bgra_roundtrip") {
    const int w = 64, h = 32;
    std::vector<uint8_t> bgra(w * h * 4);
    for (int i = 0; i < w * h; ++i) { bgra[i * 4] = 40; bgra[i * 4 + 1] = 160; bgra[i * 4 + 2] = 220; bgra[i * 4 + 3] = 255; }
    lcm_frame* f = nullptr;
    LCM_CHECK_HR(lcm_frame_from_bgra(bgra.data(), w * 4, w, h, &f));
    std::vector<uint8_t> out(w * h * 4);
    LCM_CHECK_HR(lcm_frame_to_bgra(f, out.data(), w * 4, w, h));
    lcm_frame_release(f);
    for (int c = 0; c < 3; ++c) LCM_CHECK_MSG(std::abs(out[(h / 2 * w + w / 2) * 4 + c] - bgra[c]) <= 4, "channel %d: %d vs %d", c, out[(h / 2 * w + w / 2) * 4 + c], bgra[c]);
}

LCM_TEST("frame.region_to_bgra_shows_only_that_part") {
    const int w = 640, h = 360; // left half orange, right half blue; a white block in the lower right corner
    std::vector<uint8_t> bgra(w * h * 4);
    for (int y = 0; y < h; ++y)
        for (int x = 0; x < w; ++x) {
            uint8_t* p = &bgra[(y * w + x) * 4];
            const bool left = x < w / 2, white = x >= 480 && y >= 270;
            p[0] = white ? 255 : left ? 40 : 200; p[1] = white ? 255 : left ? 160 : 60; p[2] = white ? 255 : left ? 220 : 30; p[3] = 255;
        }
    lcm_frame* f = nullptr;
    LCM_CHECK_HR(lcm_frame_from_bgra(bgra.data(), w * 4, w, h, &f));
    std::vector<uint8_t> out(160 * 90 * 4), whole(160 * 90 * 4);
    auto red = [&](int x, int y) { return static_cast<int>(out[(y * 160 + x) * 4 + 2]); };
    const lcm_rect_f quarter{0.5f, 0.5f, 0.5f, 0.5f};
    LCM_CHECK_HR(lcm_frame_region_to_bgra(f, &quarter, out.data(), 160 * 4, 160, 90));
    LCM_CHECK_MSG(red(2, 2) < 50 && red(157, 2) < 50 && red(2, 87) < 50, "blue: %d %d %d", red(2, 2), red(157, 2), red(2, 87));
    LCM_CHECK_MSG(red(157, 87) > 240 && red(83, 48) > 240 && red(76, 87) < 60, "white from the middle: %d %d %d", red(157, 87), red(83, 48), red(76, 87));
    const lcm_rect_f all{0, 0, 1, 1};
    LCM_CHECK_HR(lcm_frame_region_to_bgra(f, &all, out.data(), 160 * 4, 160, 90));
    LCM_CHECK_HR(lcm_frame_to_bgra(f, whole.data(), 160 * 4, 160, 90));
    LCM_CHECK(out == whole);
    const lcm_rect_f bad[] = {{-0.1f, 0, 0.5f, 0.5f}, {0.6f, 0, 0.5f, 1}, {0, 0, 0, 1}, {0, std::nanf(""), 1, 1}};
    for (const auto& r : bad) LCM_CHECK(FAILED(lcm_frame_region_to_bgra(f, &r, out.data(), 160 * 4, 160, 90)));
    lcm_frame_release(f);
}

LCM_TEST("frame.jpeg_roundtrip_is_marked_received") {
    const int w = 640, h = 360;
    std::vector<uint8_t> bgra(w * h * 4);
    for (int y = 0; y < h; ++y)
        for (int x = 0; x < w; ++x) {
            uint8_t* p = &bgra[(y * w + x) * 4];
            const bool left = x < w / 2;
            p[0] = left ? 40 : 200; p[1] = left ? 160 : 60; p[2] = left ? 220 : 30; p[3] = 255;
        }
    std::vector<uint8_t> jpg(w * h);
    int32_t size = 0;
    LCM_CHECK_HR(lcm_jpeg_from_bgra(bgra.data(), w * 4, w, h, 80, jpg.data(), static_cast<int32_t>(jpg.size()), &size));
    LCM_CHECK_MSG(size > 500 && size < 60000, "size %d", size);
    lcm_frame* f = nullptr;
    LCM_CHECK_HR(lcm_frame_from_jpeg(jpg.data(), size, &f));
    lcm_frame_info info{};
    LCM_CHECK_HR(lcm_frame_get_info(f, &info));
    LCM_CHECK(info.width == w && info.height == h && (info.flags & LCM_FRAME_FLAG_DECODED) != 0);
    int32_t again = 0;
    LCM_CHECK_HR(lcm_jpeg_from_frame(f, 320, 180, 70, jpg.data(), static_cast<int32_t>(jpg.size()), &again));
    LCM_CHECK(again > 300 && again < size);
    std::vector<uint8_t> out(w * h * 4);
    LCM_CHECK_HR(lcm_frame_to_bgra(f, out.data(), w * 4, w, h));
    lcm_frame_release(f);
    for (int x : {w / 4, w * 3 / 4})
        for (int c = 0; c < 3; ++c) {
            const size_t at = (static_cast<size_t>(h) / 2 * w + x) * 4 + c;
            LCM_CHECK_MSG(std::abs(out[at] - bgra[at]) <= 8, "x %d channel %d: %d vs %d", x, c, out[at], bgra[at]);
        }
    LCM_CHECK(FAILED(lcm_jpeg_from_bgra(bgra.data(), w * 4, w, h, 80, jpg.data(), 200, &size))); // never past the buffer
}

LCM_TEST("frame.jpeg_rejects_bad_input") {
    lcm_frame* f = nullptr;
    const uint8_t text[] = "not a picture at all";
    LCM_CHECK(FAILED(lcm_frame_from_jpeg(text, sizeof(text), &f)) && f == nullptr);
    std::vector<uint8_t> bgra(2048 * 64 * 4, 90), jpg(2048 * 64 * 4);
    int32_t size = 0;
    LCM_CHECK_HR(lcm_jpeg_from_bgra(bgra.data(), 2048 * 4, 2048, 64, 80, jpg.data(), static_cast<int32_t>(jpg.size()), &size));
    LCM_CHECK(FAILED(lcm_frame_from_jpeg(jpg.data(), size, &f)) && f == nullptr); // larger than allowed
    LCM_CHECK_HR(lcm_jpeg_from_bgra(bgra.data(), 640 * 4, 640, 64, 80, jpg.data(), static_cast<int32_t>(jpg.size()), &size));
    for (int cut = 1; cut < 200; cut += 7) { // truncated or damaged data must fail or decode, never crash
        lcm_frame* t = nullptr;
        if (SUCCEEDED(lcm_frame_from_jpeg(jpg.data(), cut, &t))) lcm_frame_release(t);
        std::vector<uint8_t> bad(jpg.begin(), jpg.begin() + size);
        bad[static_cast<size_t>(cut) % bad.size()] ^= 0x5A;
        t = nullptr;
        if (SUCCEEDED(lcm_frame_from_jpeg(bad.data(), size, &t))) lcm_frame_release(t);
    }
}

LCM_TEST("vcam.padded_snapshot_survives_next_read") {
    lcm_vcam_reader* r = nullptr;
    lcm_vcam_writer* w = nullptr;
    LCM_CHECK_HR(lcm_vcam_reader_create(L"UnitTest-Padded", 642, 360, &r));
    LCM_CHECK_HR(lcm_vcam_writer_create(L"UnitTest-Padded", &w));
    lcm_frame *f = nullptr, *first = nullptr, *second = nullptr;
    LCM_CHECK_HR(lcm_frame_alloc(642, 360, &f));
    LCM_CHECK_HR(lcm_frame_set_meta(f, 123, 41, 5, LCM_FRAME_FLAG_COMPOSITED));
    LCM_CHECK(lcm_vcam_writer_write(w, f) == S_OK);
    LCM_CHECK(lcm_vcam_reader_read(r, 500, nullptr, &first) == S_OK);
    LCM_CHECK_HR(lcm_frame_set_meta(f, 124, 42, 5, LCM_FRAME_FLAG_COMPOSITED));
    LCM_CHECK(lcm_vcam_writer_write(w, f) == S_OK);
    LCM_CHECK(lcm_vcam_reader_read(r, 500, nullptr, &second) == S_OK);
    lcm_frame_info a{}, b{};
    LCM_CHECK_HR(lcm_frame_get_info(first, &a));
    LCM_CHECK_HR(lcm_frame_get_info(second, &b));
    LCM_CHECK(a.sequence == 41 && b.sequence == 42 && first != second);
    LCM_CHECK(a.stride > 642 && a.uv[179 * a.stride + 641] == 128 && b.y[359 * b.stride + 641] == 16);
    lcm_frame_release(first);
    lcm_frame_release(second);
    lcm_frame_release(f);
    lcm_vcam_writer_close(w);
    lcm_vcam_reader_close(r);
}

LCM_TEST("vcam.channel_write_read_and_stale") {
    lcm_vcam_reader* r = nullptr;
    LCM_CHECK_HR(lcm_vcam_reader_create(L"UnitTest-Chan", 1280, 720, &r));
    lcm_vcam_writer* w = nullptr;
    LCM_CHECK_HR(lcm_vcam_writer_create(L"UnitTest-Chan", &w));
    int32_t rw = 0, rh = 0, active = 0;
    LCM_CHECK(lcm_vcam_writer_get_request(w, &rw, &rh, &active) == S_OK);
    LCM_CHECK(rw == 1280 && rh == 720 && active == 1);
    lcm_frame* f = nullptr;
    LCM_CHECK_HR(lcm_frame_alloc(1920, 1080, &f)); // different size: writer must scale
    LCM_CHECK_HR(lcm_frame_set_meta(f, lcm_clock_now_100ns(), 42, 5, LCM_FRAME_FLAG_COMPOSITED));
    LCM_CHECK(lcm_vcam_writer_write(w, f) == S_OK);
    lcm_frame_release(f);
    int32_t alive = 0;
    lcm_frame* got = nullptr;
    LCM_CHECK(lcm_vcam_reader_read(r, 500, &alive, &got) == S_OK && got);
    lcm_frame_info info{};
    lcm_frame_get_info(got, &info);
    LCM_CHECK(info.width == 1280 && info.height == 720 && info.sequence == 42 && alive == 1);
    lcm_frame_release(got);
    // Same frame is not returned twice.
    LCM_CHECK(lcm_vcam_reader_read(r, 500, &alive, &got) == S_FALSE);
    Sleep(120);
    LCM_CHECK(lcm_vcam_reader_read(r, 100, &alive, &got) == S_FALSE && alive == 0);
    lcm_vcam_writer_close(w);
    lcm_vcam_reader_close(r);
}

// One writer per channel (review R3): a live writer of another process keeps the channel; a stale one is taken over.
LCM_TEST("vcam.channel_single_writer") {
    lcm_vcam_reader* r = nullptr;
    LCM_CHECK_HR(lcm_vcam_reader_create(L"UnitTest-Owner", 640, 360, &r));
    HANDLE m = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, L"Local\\LanCamera.VCam.UnitTest-Owner.Map");
    LCM_CHECK(m != nullptr);
    auto* h = static_cast<lcvcam::ChannelHeader*>(MapViewOfFile(m, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, sizeof(lcvcam::ChannelHeader)));
    LCM_CHECK(h != nullptr);
    // Pretend another live process (pid 4, System) is writing right now.
    h->producer_pid = 4;
    h->producer_heartbeat_100ns = lcm_clock_now_100ns();
    lcm_vcam_writer* w = nullptr;
    LCM_CHECK_HR(lcm_vcam_writer_create(L"UnitTest-Owner", &w));
    lcm_frame* f = nullptr;
    LCM_CHECK_HR(lcm_frame_alloc(640, 360, &f));
    LCM_CHECK_HR(lcm_frame_set_meta(f, lcm_clock_now_100ns(), 7, 5, LCM_FRAME_FLAG_COMPOSITED));
    LCM_CHECK(lcm_vcam_writer_write(w, f) == S_FALSE);
    LCM_CHECK(lcm_vcam_writer_owner_busy(w) == 1);
    LCM_CHECK(h->producer_pid == 4);
    // The other writer stops: after its heartbeat is older than 2 s the channel can be taken over.
    h->producer_heartbeat_100ns = lcm_clock_now_100ns() - 30'000'000;
    Sleep(300); // EnsureOpen retries at most every 250 ms
    LCM_CHECK(lcm_vcam_writer_write(w, f) == S_OK);
    LCM_CHECK(lcm_vcam_writer_owner_busy(w) == 0);
    LCM_CHECK(h->producer_pid == GetCurrentProcessId());
    // A takeover by someone else while we write: we stop writing instead of interleaving frames.
    h->producer_pid = 4;
    LCM_CHECK(lcm_vcam_writer_write(w, f) == S_FALSE);
    LCM_CHECK(lcm_vcam_writer_owner_busy(w) == 1);
    lcm_frame_release(f);
    lcm_vcam_writer_close(w);
    UnmapViewOfFile(h);
    CloseHandle(m);
    lcm_vcam_reader_close(r);
}

LCM_TEST("vcam.channel_name_validation") {
    lcm_vcam_writer* w = nullptr;
    LCM_CHECK(FAILED(lcm_vcam_writer_create(L"bad\\name", &w)));
    LCM_CHECK(FAILED(lcm_vcam_writer_create(L"", &w)));
}
