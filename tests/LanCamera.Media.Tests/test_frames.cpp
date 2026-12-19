// Frame / conversion / vcam channel tests. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "test_framework.h"
#include "lancamera_media.h"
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

LCM_TEST("vcam.channel_name_validation") {
    lcm_vcam_writer* w = nullptr;
    LCM_CHECK(FAILED(lcm_vcam_writer_create(L"bad\\name", &w)));
    LCM_CHECK(FAILED(lcm_vcam_writer_create(L"", &w)));
}
