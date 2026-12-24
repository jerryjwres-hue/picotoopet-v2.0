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
// Stable, numeric failure boundaries only. No media, file paths, device identity
// or raw exception text. Existing playback ABI structs retain their exact layout.
enum R7FailureStage : std::uint32_t {
    R7_FAILURE_TICK_BOUNDARY=1, R7_FAILURE_MUTE_VERIFY=2, R7_FAILURE_UNDERRUN=3,
    R7_FAILURE_AUDIO_DECODE=4, R7_FAILURE_PCM_SHAPE=5, R7_FAILURE_PCM_CONTINUITY=6,
    R7_FAILURE_PCM_BOUND=7, R7_FAILURE_PCM_DURATION=8, R7_FAILURE_PCM_RETAINED_EDGE=9,
    R7_FAILURE_PCM_SUBMIT=10, R7_FAILURE_VIDEO_DECODE=11, R7_FAILURE_VIDEO_SHAPE=12,
    R7_FAILURE_VIDEO_ORIGIN=13, R7_FAILURE_VIDEO_CADENCE=14, R7_FAILURE_VIDEO_DRAIN_COVERAGE=15,
    R7_FAILURE_START=16, R7_FAILURE_CLOCK_SAMPLE=17, R7_FAILURE_CLOCK_MONOTONIC=18,
    R7_FAILURE_PAUSED_CLOCK=19, R7_FAILURE_CLOCK_BEYOND_SUBMITTED=20,
    R7_FAILURE_AUDIO_COVERAGE=21, R7_FAILURE_VIDEO_STARVATION=22, R7_FAILURE_FRAME_LATENESS=23,
    R7_FAILURE_TERMINAL_STOP=24, R7_FAILURE_TERMINAL_BOUNDS=25,
    R7_FAILURE_TERMINAL_COVERAGE=26, R7_FAILURE_PAUSE=27, R7_FAILURE_RESUME=28,
    R7_FAILURE_SET_MUTE=29
};
enum R7DecoderStage : std::uint32_t {
    R7_DECODER_OUTPUT_SETUP=1, R7_DECODER_OUTPUT_PROCESS=2, R7_DECODER_OUTPUT_CHANGE=3,
    R7_DECODER_PTS_COPY=4, R7_DECODER_READ=5, R7_DECODER_READ_FLAGS=6,
    R7_DECODER_SAMPLE=7, R7_DECODER_INPUT=8, R7_DECODER_NOTIFY_END=9, R7_DECODER_DRAIN=10
};
constexpr std::uint32_t R7_DIAG_AUDIO_EOF=1u, R7_DIAG_AUDIO_DRAINING=2u, R7_DIAG_AUDIO_DONE=4u,
    R7_DIAG_VIDEO_EOF=8u, R7_DIAG_VIDEO_DRAINING=16u, R7_DIAG_VIDEO_DONE=32u,
    R7_DIAG_PCM_ORIGIN=64u, R7_DIAG_PCM_TAIL_TRIMMED=128u, R7_DIAG_RAW_CLOCK_VALID=256u,
    R7_DIAG_PADDING_KNOWN=512u, R7_DIAG_DEVICE_STARTED=1024u, R7_DIAG_DEVICE_RUNNING=2048u,
    R7_DIAG_MUTED=4096u, R7_DIAG_PAUSED=8192u, R7_DIAG_ENDED=16384u;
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
struct R7FailureSnapshot {
    std::uint32_t size,version,stage,status,flags,audioStage,videoStage,
        lastAudioReaderFlags,lastVideoReaderFlags,audioReads,audioInputs,audioOutputs,
        videoReads,videoInputs,videoOutputs,expectedVideoFrames,decodedVideoFrames,
        returnedVideoFrames,pendingPcmFrames,queuedVideoFrames,paddingFrames,
        deviceCapacity,lastPcmCount,noClockTicks;
    // Time values are 100-ns units. Unknown signed values are -1 (a
    // real priming timestamp can be negative; consult PCM-origin flag).
    // A raw device clock reading is valid only with RAW_CLOCK_VALID.
    std::int64_t pcmFirstPts,lastPcmPts,lastPcmDuration,mediaAudioOrigin,
        rawVideoOrigin,lastVideoPts,lastCompressedVideoPts,clockPts,rawClockTicks,duration;
    std::uint64_t decodedPcm,skippedPcm,maxPcm,submittedPcm,devicePosition,deviceFrequency;
};
#pragma pack(pop)
static_assert(sizeof(void*)==8 && sizeof(R7Facts)==40 && offsetof(R7Facts,duration100ns)==16);
static_assert(sizeof(R7TickResult)==80 && offsetof(R7TickResult,framePts100ns)==32 &&
    offsetof(R7TickResult,audioSubmittedFrames)==56);
static_assert(sizeof(R7FailureSnapshot)==224 && offsetof(R7FailureSnapshot,pcmFirstPts)==96 &&
    offsetof(R7FailureSnapshot,decodedPcm)==176);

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
// Owner/token-bound read of the first cached failure, available only before
// Close. Does not call the media source/device, log, allocate, or change state.
extern "C" R7_API HRESULT __stdcall R7GetFailureSnapshot(void* session,R7FailureSnapshot* result) noexcept;
extern "C" R7_API HRESULT __stdcall R7Close(void* session) noexcept;
#undef R7_API
