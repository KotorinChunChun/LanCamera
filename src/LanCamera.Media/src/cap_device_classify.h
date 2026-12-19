// Capture device classification (pure functions, header-only so tests can include it).
// Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Signal-loop prevention depends on this: only devices classified PHYSICAL may be
// offered as sendable inputs by default. Rules are conservative: anything that is
// not clearly a hardware bus device is NOT physical (UNKNOWN when unsure).
#pragma once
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

// Best format for format_index = -1: 3840x2160@30, else 1920x1080@30, else the
// largest area and then the highest rate. Returns the position in the array or -1.
inline int PickBestFormat(const lcm_format* items, int count) {
    auto is30 = [](const lcm_format& f) { const double r = FormatFps(f); return r > 29.5 && r < 30.5; };
    auto better_subtype = [](const lcm_format& a, const lcm_format& b) { return SubtypeRank(a.subtype) < SubtypeRank(b.subtype); };
    for (const auto [w, h] : {std::pair{3840, 2160}, std::pair{1920, 1080}}) {
        int best = -1;
        for (int i = 0; i < count; ++i) {
            const auto& f = items[i];
            if (f.width == w && f.height == h && is30(f) && (best < 0 || better_subtype(f, items[best]))) best = i;
        }
        if (best >= 0) return best;
    }
    int best = -1;
    for (int i = 0; i < count; ++i) {
        const auto& f = items[i];
        if (f.width <= 0 || f.height <= 0) continue;
        if (best < 0) { best = i; continue; }
        const auto& b = items[best];
        const int64_t af = static_cast<int64_t>(f.width) * f.height, ab = static_cast<int64_t>(b.width) * b.height;
        if (af != ab) { if (af > ab) best = i; continue; }
        const double rf = FormatFps(f), rb = FormatFps(b);
        if (rf > rb + 0.01) { best = i; continue; }
        if (rf > rb - 0.01 && better_subtype(f, b)) best = i;
    }
    return best;
}

} // namespace lcm::cap
