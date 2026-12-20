// Capture device classification (pure functions, header-only so tests can include it).
// Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Signal-loop prevention depends on this: only devices classified PHYSICAL may be
// offered as sendable inputs by default. Rules are conservative: anything that is
// not clearly a hardware bus device is NOT physical (UNKNOWN when unsure).
#pragma once
#include <algorithm>
#include <cwctype>
#include <string>
#include <utility>
#include "lancamera_media.h"
#include "lancamera_vcam_ids.h"

namespace lcm::cap {

inline std::wstring ToLowerW(const wchar_t* s) {
    std::wstring r = s ? s : L"";
    for (auto& c : r) c = static_cast<wchar_t>(std::towlower(c));
    return r;
}

inline bool ContainsW(const std::wstring& hay, const wchar_t* needle) { return hay.find(needle) != std::wstring::npos; }
inline bool StartsWithW(const std::wstring& s, const wchar_t* prefix) { return s.rfind(prefix, 0) == 0; }

// "\\?\usb#vid_1e4e&pid_0103&mi_00#6&261061c2&0&0000#{guid}\global" -> "usb#vid_1e4e&pid_0103&mi_00#6&261061c2&0&0000"
// (bus#hardware-id#instance, lower-case). Returns "" if the link does not have that shape.
inline std::wstring HardwareKeyFromSymlink(const wchar_t* symlink) {
    std::wstring s = ToLowerW(symlink);
    if (StartsWithW(s, L"\\\\?\\") || StartsWithW(s, L"\\\\.\\") || StartsWithW(s, L"\\??\\")) s = s.substr(4);
    size_t pos = 0;
    for (int i = 0; i < 3; ++i) {
        const size_t next = s.find(L'#', pos);
        if (next == std::wstring::npos) {
            if (i == 2) { // no interface GUID part: take the rest up to a '\'
                const size_t bs = s.find(L'\\', pos);
                return s.substr(0, bs == std::wstring::npos ? s.size() : bs);
            }
            return L"";
        }
        if (i == 2) return s.substr(0, next);
        pos = next + 1;
    }
    return L"";
}

// Name fragments of known software / virtual cameras (lower-case).
inline constexpr const wchar_t* kVirtualNameHints[] = {
    L"virtual", L"obs-camera", L"obs camera", L"obs virtual", L"snap camera", L"xsplit", L"manycam",
    L"nvidia broadcast", L"droidcam", L"iriun", L"camo", L"mmhmm", L"epoccam", L"e2esoft", L"splitcam", L"youcam",
    L"vcam", L"webcamoid", L"avatarify", L"chromacam", L"camtwist", L"ndi webcam", L"newtek", L"streamlabs",
    L"vmix", L"screen capture", L"desktop capture", L"emulat", L"dummy", L"fake", L"loopback", L"webcam utility",
    L"windows studio", L"phone link", L"continuity",
};

// Name / link fragments of remote-desktop redirected cameras (lower-case).
inline constexpr const wchar_t* kRedirectHints[] = {
    L"remote desktop", L"rdcamera", L"rdp", L"tsusb", L"terminal services", L"remotefx", L"remote camera",
    L"citrix", L"vmware", L"horizon", L"redirect",
};

// Classifies a capture device by MF symbolic link and friendly name.
inline int32_t ClassifyDevice(const wchar_t* symlink, const wchar_t* friendly_name) {
    const std::wstring link = ToLowerW(symlink);
    const std::wstring name = ToLowerW(friendly_name);
    const std::wstring clsid = ToLowerW(LCM_VCAM_SOURCE_CLSID_STRING);
    const std::wstring clsid_bare = clsid.substr(1, clsid.size() - 2); // without braces
    const std::wstring own = ToLowerW(LCM_VCAM_FRIENDLY_NAME);

    // 1. LanCamera's own virtual camera (most important: never re-send our own output).
    if (ContainsW(name, own.c_str()) || ContainsW(link, clsid_bare.c_str()) || ContainsW(link, L"lancamera"))
        return LCM_DEVICE_KIND_LANCAMERA;
    if (link.empty()) return LCM_DEVICE_KIND_UNKNOWN;

    // 2. Remote-desktop redirected cameras.
    for (const wchar_t* h : kRedirectHints)
        if (ContainsW(name, h) || ContainsW(link, h)) return LCM_DEVICE_KIND_REDIRECTED;
    if (StartsWithW(link, L"\\\\?\\root#") || StartsWithW(link, L"\\\\?\\tsbus") || StartsWithW(link, L"\\\\?\\umb#"))
        return LCM_DEVICE_KIND_REDIRECTED;

    // 3. Software devices (Frame Server virtual cameras, MFCreateVirtualCamera, vendor apps).
    if (StartsWithW(link, L"\\\\?\\swd#")) return LCM_DEVICE_KIND_VIRTUAL;
    for (const wchar_t* h : kVirtualNameHints)
        if (ContainsW(name, h)) return LCM_DEVICE_KIND_VIRTUAL;

    // 4. Hardware buses only. USB must carry a vendor id, PCI a vendor id.
    const std::wstring key = HardwareKeyFromSymlink(symlink);
    if (StartsWithW(link, L"\\\\?\\usb#") && StartsWithW(key, L"usb#vid_")) return LCM_DEVICE_KIND_PHYSICAL;
    if (StartsWithW(link, L"\\\\?\\pci#") && StartsWithW(key, L"pci#ven_")) return LCM_DEVICE_KIND_PHYSICAL;

    // Anything else (ACPI/MIPI sensors, unknown enumerators) is not trusted as physical.
    return LCM_DEVICE_KIND_UNKNOWN;
}

// Subtype preference among formats with equal size and rate: uncompressed first
// (no decode latency / artefacts), then MJPEG, then anything else.
inline int SubtypeRank(uint32_t fourcc) {
    switch (fourcc) {
    case LCM_FOURCC('N', 'V', '1', '2'): return 0;
    case LCM_FOURCC('Y', 'U', 'Y', '2'): return 1;
    case LCM_FOURCC('M', 'J', 'P', 'G'): return 2;
    case LCM_FOURCC('H', '2', '6', '4'): return 4;
    default: return 3;
    }
}

inline double FormatFps(const lcm_format& f) { return f.fps_den > 0 ? static_cast<double>(f.fps_num) / f.fps_den : 0.0; }

// A rate that counts as "30 fps" for the automatic choice: 30, 29.97 (30000/1001) and
// driver rounding such as 30.0003 (10000000/333333). Higher rates also qualify.
inline constexpr double kFullRateMinFps = 29.9;
inline bool IsFullRate(double fps) { return fps >= kFullRateMinFps; }

// Result of the automatic format choice (the single decision point; the managed
// runtime always opens physical cameras with format_index = -1 and only displays this).
struct FormatChoice {
    int pick = -1;                          // position in the array, -1 if none
    int32_t reason = LCM_FORMAT_REASON_NONE; // LCM_FORMAT_REASON_*
    double uhd_best_fps = 0;                // best 3840x2160 rate offered (0 = no 4K)
    double fhd_best_fps = 0;                // best 1920x1080 rate offered (0 = no 1080p)
};

// Ordering inside one candidate group. Full-rate formats first; among full-rate formats
// the rate closest to 30 wins (4K60 is not taken over 4K30: the output is 30 fps and
// 60 fps only costs USB bandwidth and decode time); below full rate the higher rate
// wins. Then the subtype rank, then the earlier entry (stable).
inline bool BetterRate(const lcm_format& a, const lcm_format& b) {
    const double ra = FormatFps(a), rb = FormatFps(b);
    const bool fa = IsFullRate(ra), fb = IsFullRate(rb);
    if (fa != fb) return fa;
    if (ra < rb - 0.01 || ra > rb + 0.01) return fa ? ra < rb : ra > rb;
    return SubtypeRank(a.subtype) < SubtypeRank(b.subtype);
}

// Automatic choice for format_index = -1:
//   1. 3840x2160 at >= 29.97 fps (UHD),
//   2. else 1920x1080 at >= 29.97 fps (FHD_NO_UHD, or FHD_UHD_LOW_RATE when 4K exists only
//      at a lower rate: 4K15 is deliberately not taken over 1080p30, the reason says so),
//   3. else the best remaining format: full rate first, then the largest area, then the rate (FALLBACK).
// Entries with a non-positive size or rate are ignored.
inline FormatChoice ChooseFormat(const lcm_format* items, int count) {
    FormatChoice r;
    if (!items || count <= 0) return r;
    auto valid = [](const lcm_format& f) { return f.width > 0 && f.height > 0 && FormatFps(f) > 0; };
    for (int i = 0; i < count; ++i) {
        const auto& f = items[i];
        if (!valid(f)) continue;
        if (f.width == 3840 && f.height == 2160) r.uhd_best_fps = (std::max)(r.uhd_best_fps, FormatFps(f));
        if (f.width == 1920 && f.height == 1080) r.fhd_best_fps = (std::max)(r.fhd_best_fps, FormatFps(f));
    }
    for (const auto [w, h] : {std::pair{3840, 2160}, std::pair{1920, 1080}}) {
        int best = -1;
        for (int i = 0; i < count; ++i) {
            const auto& f = items[i];
            if (!valid(f) || f.width != w || f.height != h || !IsFullRate(FormatFps(f))) continue;
            if (best < 0 || BetterRate(f, items[best])) best = i;
        }
        if (best >= 0) {
            r.pick = best;
            r.reason = w == 3840 ? LCM_FORMAT_REASON_UHD : (r.uhd_best_fps > 0 ? LCM_FORMAT_REASON_FHD_UHD_LOW_RATE : LCM_FORMAT_REASON_FHD_NO_UHD);
            return r;
        }
    }
    int best = -1;
    for (int i = 0; i < count; ++i) {
        const auto& f = items[i];
        if (!valid(f)) continue;
        if (best < 0) { best = i; continue; }
        const auto& b = items[best];
        const bool ff = IsFullRate(FormatFps(f)), fb = IsFullRate(FormatFps(b));
        if (ff != fb) { if (ff) best = i; continue; }
        const int64_t af = static_cast<int64_t>(f.width) * f.height, ab = static_cast<int64_t>(b.width) * b.height;
        if (af != ab) { if (af > ab) best = i; continue; }
        if (BetterRate(f, b)) best = i;
    }
    if (best >= 0) {
        r.pick = best;
        r.reason = LCM_FORMAT_REASON_FALLBACK;
    }
    return r;
}

// Position of the automatic choice, or -1.
inline int PickBestFormat(const lcm_format* items, int count) { return ChooseFormat(items, count).pick; }

} // namespace lcm::cap
