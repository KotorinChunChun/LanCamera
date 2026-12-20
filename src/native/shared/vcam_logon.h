#pragma once
#include <windows.h>
#include <sddl.h>
#include <cwchar>
#include <memory>
#include <new>
#include "lancamera_vcam_ids.h"

namespace lcvcam {
// A logon SID is different even for two simultaneous sessions of the same user.
inline constexpr GUID kLogonAttribute = {0x3926d593,0x72a4,0x49ed,{0x91,0x14,0xa6,0x41,0xa8,0x87,0x43,0x7d}};
inline constexpr wchar_t kPrefix[] = L"LanCamera.Logon.";

inline bool IsLogonSid(PCWSTR text) {
    if (!text || wcsncmp(text, L"S-1-5-5-", 8) != 0) return false;
    PSID sid = nullptr;
    if (!ConvertStringSidToSidW(text, &sid)) return false;
    PWSTR canonical = nullptr;
    const bool valid = IsWellKnownSid(sid, WinLogonIdsSid) &&
        ConvertSidToStringSidW(sid, &canonical) && wcscmp(text, canonical) == 0;
    LocalFree(canonical);
    LocalFree(sid);
    return valid;
}

inline HRESULT GetLogon(wchar_t (&out)[48]) {
    DWORD size = 0;
    GetTokenInformation(GetCurrentProcessToken(), TokenLogonSid, nullptr, 0, &size);
    if (!size) return HRESULT_FROM_WIN32(GetLastError());
    std::unique_ptr<BYTE[]> buffer(new (std::nothrow) BYTE[size]);
    if (!buffer) return E_OUTOFMEMORY;
    if (!GetTokenInformation(GetCurrentProcessToken(), TokenLogonSid, buffer.get(), size, &size))
        return HRESULT_FROM_WIN32(GetLastError());
    auto groups = reinterpret_cast<TOKEN_GROUPS*>(buffer.get());
    PWSTR sid = nullptr;
    if (groups->GroupCount != 1 || !ConvertSidToStringSidW(groups->Groups[0].Sid, &sid)) return E_ACCESSDENIED;
    const bool valid = IsLogonSid(sid) && wcscpy_s(out, sid) == 0;
    LocalFree(sid);
    return valid ? S_OK : E_ACCESSDENIED;
}

inline bool Scoped(PCWSTR name) {
    return name && _wcsnicmp(name, kPrefix, ARRAYSIZE(kPrefix) - 1) == 0;
}
} // namespace lcvcam
