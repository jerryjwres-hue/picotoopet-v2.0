// First-party fixed local playback ABI. Trusted managed admission supplies an
// immutable unnamed READONLY IStream; no path/URL/provider is an ABI input.
#pragma once
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <objidl.h>
#include <cstddef>
#include <cstdint>

constexpr std::uint32_t R7_ABI_VERSION=1;
constexpr std::uint32_t R7_FRAME_READY=1u, R7_ENDED=2u, R7_PAUSED=4u,
    R7_MUTED=8u, R7_AUDIO_CLOCK_VALID=16u;
#pragma pack(push,8)
struct R7Facts {
    std::uint32_t size,version;
    std::uint64_t bytes;
    std::int64_t duration100ns;
    std::uint32_t width,height,rate,channels;
};
struct R7TickResult {
    std::uint32_t size,version,flags,status;
    std::uint32_t width,height,stride,bytesWritten;
    std::int64_t framePts100ns,clockPts100ns,duration100ns;
    std::uint64_t audioSubmittedFrames,deviceClockPosition,deviceClockFrequency;
};
#pragma pack(pop)
static_assert(sizeof(void*)==8 && sizeof(R7Facts)==40 && offsetof(R7Facts,duration100ns)==16);
static_assert(sizeof(R7TickResult)==80 && offsetof(R7TickResult,framePts100ns)==32 &&
    offsetof(R7TickResult,audioSubmittedFrames)==56);

#ifdef R7_LOCAL_MEDIA_BUILD
#define R7_API __declspec(dllexport)
#else
#define R7_API __declspec(dllimport)
#endif
// All operations are synchronous on the creating dedicated MTA. Handle is an
// opaque generation token, not a pointer. Open starts NO playback before Tick;
// device session is muted before any Start. Only explicit managed Play calls it.
// Close on owner thread retires the handle regardless of cleanup HRESULT.
// RPC_E_WRONG_THREAD does not retire a handle. Never call Close from a finalizer.
extern "C" R7_API HRESULT __stdcall R7Open(IStream* admitted,const R7Facts* facts,void** session) noexcept;
extern "C" R7_API HRESULT __stdcall R7Tick(void* session,std::uint8_t* bgra,std::uint32_t capacity,R7TickResult* result) noexcept;
extern "C" R7_API HRESULT __stdcall R7SetPaused(void* session,int paused) noexcept;
extern "C" R7_API HRESULT __stdcall R7SetMuted(void* session,int muted) noexcept;
extern "C" R7_API HRESULT __stdcall R7Close(void* session) noexcept;
#undef R7_API
