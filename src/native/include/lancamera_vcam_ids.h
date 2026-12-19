// LanCamera virtual camera identifiers. Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
// CLSID of the LanCamera virtual camera media source (COM in-proc server LanCamera.VirtualCamera.dll).
#define LCM_VCAM_SOURCE_CLSID_STRING L"{24B627AD-423E-4969-9527-7B82393C219F}"
// {24B627AD-423E-4969-9527-7B82393C219F}
#define LCM_VCAM_SOURCE_CLSID_INIT { 0x24b627ad, 0x423e, 0x4969, { 0x95, 0x27, 0x7b, 0x82, 0x39, 0x3c, 0x21, 0x9f } }
// Shared-memory channel used by the real virtual camera (see vcam_shm.h).
#define LCM_VCAM_CHANNEL L"LanCamera"
// Friendly name shown in Teams / Zoom camera lists.
#define LCM_VCAM_FRIENDLY_NAME L"LanCamera"
