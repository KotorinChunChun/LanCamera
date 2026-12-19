// Internal helpers shared by devices.cpp and capture.cpp. Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <wrl/client.h>
#include <string>
#include <vector>
#include "lancamera_media.h"
#include "common.h"

namespace lcm::cap {

// Converts an MF subtype GUID to a fourcc (Data1 for FOURCC-based subtypes).
uint32_t SubtypeToFourcc(const GUID& subtype);
// Creates the media source of a video capture device by symbolic link.
HRESULT CreateDeviceSource(const wchar_t* device_id, Microsoft::WRL::ComPtr<IMFMediaSource>& source);
// Lists the native media types of the first video stream of a source.
HRESULT ReadFormats(IMFMediaSource* source, std::vector<lcm_format>& out);
// Enumerates all video capture devices (with kind and hardware key).
HRESULT EnumerateDevices(std::vector<lcm_device_info>& out);
// True if a capture device with this symbolic link (case-insensitive) is present.
bool DevicePresent(const wchar_t* device_id);

// Allocates a frame with the exact layout of lcm::AllocFrame but without clearing
// the planes (the caller overwrites every visible byte). Released by lcm_frame_release.
Frame* AllocFrameUninit(int32_t width, int32_t height);

// Reads a boolean-ish environment variable (process environment, not CRT).
std::wstring GetEnvW(const wchar_t* name);

} // namespace lcm::cap
