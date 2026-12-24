// Native product contract tests. Public synthetic numeric pixel data only:
// no MP4/audio fixture, source resolver, media device, user data, or production app.
#include "local_editorial_media.h"
#include "local_editorial_media_policy.h"
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <limits>
#include <type_traits>

using namespace r7;
static_assert(sizeof(R7Facts)==40 && offsetof(R7Facts,duration100ns)==16);
static_assert(sizeof(R7TickResult)==80 && offsetof(R7TickResult,framePts100ns)==32
    && offsetof(R7TickResult,audioSubmittedFrames)==56);
// R7_NATIVE_FAILURE_SNAPSHOT_REQUIRED: existing native facts/tick ABI unchanged.
// A read-only owner-bound failure snapshot preserves the actual first failure.
static_assert(sizeof(R7FailureSnapshot)==224 && offsetof(R7FailureSnapshot,pcmFirstPts)==96
    && offsetof(R7FailureSnapshot,decodedPcm)==176);
static_assert(R7_FAILURE_PCM_DURATION==8u && R7_FAILURE_TERMINAL_COVERAGE==26u);
static_assert(R7_FRAME_READY==1u && R7_ENDED==2u && R7_PAUSED==4u &&
    R7_MUTED==8u && R7_AUDIO_CLOCK_VALID==16u);
static_assert(kMaxSnapshotBytes==128ull*1024*1024 && kMaxBgraBytes==32ull*1024*1024);
static_assert(kMaxBufferedVideoFrames==2u && kMaxPcmSeconds==2u);

static void check(bool condition,const char* label) {
    if(!condition){std::fprintf(stderr,"R7_NATIVE_CONTRACT_RED: %s\n",label);std::exit(1);}
}
int main() {
    // Pure policy functions are the exact production routines, not test mirrors.
    R7Facts good{sizeof(R7Facts),R7_ABI_VERSION,33000000,450000000,1080,1920,48000,1};
    check(validFacts(good),"valid admitted facts");
    auto bad=good;bad.bytes=kMaxSnapshotBytes+1;check(!validFacts(bad),"oversize snapshot");
    bad=good;bad.width=UINT32_MAX;check(!validFacts(bad),"overflowing frame dimension");
    bad=good;bad.rate=0;check(!validFacts(bad),"two-track admission cannot become silent-only");
    bad=good;bad.channels=3;check(!validFacts(bad),"unsupported PCM channels");
    bad=good;bad.duration100ns=6000000001ll;check(!validFacts(bad),"duration bounded");
    check(frameBytes(good.width,good.height)==8294400u,"exact active BGRA bytes");
    check(frameBytes(4096,4096)==0u,"frame cap");
    check(allowedGeometry(1088,1920,1080,1920,true,true),"exact aligned right crop");
    check(!allowedGeometry(1088,1920,1080,1920,false,false),"padding without aperture");
    check(!allowedGeometry(1088,1920,1080,1920,true,false),"wrong aperture");
    check(!allowedGeometry(1104,1920,1080,1920,true,true),"arbitrary coded size");
    check(clockTicks(6000u,48000u)==1250000,"exact device clock time");
    check(clockTicks(0u,48000u)==0 && clockTicks(1u,0u)==-1,"invalid frequency rejected");
    check(clockTicks(std::numeric_limits<std::uint64_t>::max(),1u)==-1,"clock overflow bounded");
    check(dueFrame(1250000,1250000) && !dueFrame(1250001,1250000),"frame never rendered early");
    check(!dueFrame(-1,0) && !dueFrame(1,-1),"invalid timeline");
    check(expectedCfrFrames(10000000,24,1)==24 && cfrFrameTicks(1,24,1)==416667,"ordinary CFR complete coverage");
    check(expectedCfrFrames(9950000,30000,1001)==0,"non-matching duration rejects incomplete CFR count");
    check(cfrFrameTicks(2,24,1)==833333 && cfrFrameTicks(24,24,1)==10000000,"rational cadence rounded each actual frame");
    check(expectedCfrFrames(10000000,0,1)==0 && cfrFrameTicks(1,UINT32_MAX,1)==-1,"invalid CFR rate");
    check(pcmDeclaredDurationOk(213333,1024,1024,false,48000),"ordinary actual PCM duration");
    check(pcmDeclaredDurationOk(53333,1024,256,true,48000),"real trimmed PCM edge duration");
    check(!pcmDeclaredDurationOk(53333,1024,1024,false,48000),"partial midstream PCM forbidden");
    check(!pcmDeclaredDurationOk(53333,1024,128,true,48000),"partial duration must match retained PCM");
    check(validPcmQueue(48000,96000) && !validPcmQueue(48000,96001),"PCM queue bounded");
    // R7_AAC_DRAIN_SUFFIX_REQUIRED. Numeric synthetic 100-ms example only:
    // full selected 4800 PCM frames already submitted, 5 full decoded AAC
    // packets (5120 frames), exact EOF/drain with one accepted packet pending.
    AacDrainSuffixContext suffix{};
    suffix.rate=48000;suffix.duration=1000000;suffix.pcmFirst=0;suffix.mediaOrigin=0;
    suffix.decoded=5120;suffix.skipped=0;suffix.maximum=4800;suffix.submitted=4800;
    suffix.pending=0;suffix.inputs=6;suffix.outputs=5;
    suffix.originKnown=true;suffix.trimmedTail=true;suffix.sourceEof=true;suffix.draining=true;
    const auto tailPts=1066667ll;
    check(aacDrainSuffixPtsAllowed(suffix,tailPts),"one actual contiguous out-of-edit AAC drain packet");
    check(aacDrainSuffixPacketAllowed(suffix,tailPts,1024,213333,-1),"whole actual drain packet duration");
    check(aacDrainSuffixPacketAllowed(suffix,tailPts,1024,-1,-1),"decoder duration not supplied, actual count checked");
    check(aacDrainSuffixPacketAllowed(suffix,tailPts,1024,106667,106667),
          "short duration matches actually measured final compressed sample");
    check(!aacDrainSuffixPacketAllowed(suffix,tailPts,1024,106667,-1),
          "unverified short duration forbidden");
    check(!aacDrainSuffixPacketAllowed(suffix,tailPts,1024,106667,100000),
          "different actual compressed duration forbidden");
    check(!aacDrainSuffixPacketAllowed(suffix,tailPts,1024,0,0),
          "zero duration is not absent or a compressed short duration");
    check(!aacDrainSuffixPacketAllowed(suffix,tailPts,1023,213333,-1) &&
          !aacDrainSuffixPacketAllowed(suffix,tailPts,1025,213333,-1),
          "drain suffix exactly one AAC frame only");
    check(!aacDrainSuffixPtsAllowed(suffix,999999) &&
          !aacDrainSuffixPtsAllowed(suffix,1000000) &&
          !aacDrainSuffixPtsAllowed(suffix,tailPts+1000) &&
          !aacDrainSuffixPtsAllowed(suffix,tailPts-1000),
          "strictly out of edit and actual contiguous PCM timestamp");
    auto invalidSuffix=suffix;invalidSuffix.submitted=4799;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"never conceal missing edited PCM");
    invalidSuffix=suffix;invalidSuffix.pending=1;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"never bypass outstanding edited PCM");
    invalidSuffix=suffix;invalidSuffix.originKnown=false;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"PCM origin not proven");
    invalidSuffix=suffix;invalidSuffix.trimmedTail=false;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"no actual preceding partial trim");
    invalidSuffix=suffix;invalidSuffix.sourceEof=false;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"real source EOF required");
    invalidSuffix=suffix;invalidSuffix.draining=false;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"real MFT drain required");
    invalidSuffix=suffix;invalidSuffix.alreadyDiscarded=true;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"a second discarded packet forbidden");
    invalidSuffix=suffix;invalidSuffix.inputs=7;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"exactly one accepted AAC input outstanding");
    invalidSuffix=suffix;invalidSuffix.decoded=5121;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"actual prior whole AAC decoding count");
    invalidSuffix=suffix;invalidSuffix.duration=853333;invalidSuffix.maximum=4095;invalidSuffix.submitted=4095;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"previous overflow cannot be a whole second tail");
    invalidSuffix=suffix;invalidSuffix.maximum=4799;invalidSuffix.submitted=4799;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"target must match admitted edit duration");
    invalidSuffix=suffix;invalidSuffix.rate=0;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"invalid media rate rejected");
    invalidSuffix=suffix;invalidSuffix.duration=0;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"zero duration rejected");
    invalidSuffix=suffix;invalidSuffix.duration=std::numeric_limits<std::int64_t>::max();
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"duration arithmetic prebound");
    invalidSuffix=suffix;invalidSuffix.decoded=std::numeric_limits<std::uint64_t>::max();
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"decoded arithmetic prebound");
    invalidSuffix=suffix;invalidSuffix.skipped=std::numeric_limits<std::uint64_t>::max();
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"skip arithmetic prebound");
    invalidSuffix=suffix;invalidSuffix.outputs=UINT32_MAX;invalidSuffix.inputs=0;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"input/output arithmetic prebound");
    invalidSuffix=suffix;invalidSuffix.pcmFirst=std::numeric_limits<std::int64_t>::min();
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"origin arithmetic prebound");
    invalidSuffix=suffix;invalidSuffix.mediaOrigin=1;
    check(!aacDrainSuffixPtsAllowed(invalidSuffix,tailPts),"proven PCM origin consistency required");
    std::puts("R7_AAC_DRAIN_SUFFIX_TESTS=PASS; BOUNDED_ONE_FRAME_DISCARD; NO_MEDIA_DEVICE");
    // 4x2 coded surface, 2x2 active crop. Padding (Y=255 and UV 255)
    // must never be rendered. Numerical pixel data, not generated audio.
    const std::array<std::uint8_t,12> coded{16,235,255,255,16,235,255,255,128,128,255,255};
    std::array<std::uint8_t,20> bgra{};bgra.fill(0x5a);
    check(convertNv12(coded.data(),coded.size(),4,2,4,2,2,ColorMatrix::Bt709,
        ColorRange::Limited,bgra.data(),16),"crop conversion");
    for(std::size_t row=0;row<2;++row){
        auto i=row*8u;check(bgra[i]==0&&bgra[i+1]==0&&bgra[i+2]==0&&bgra[i+3]==255,"limited black");
        check(bgra[i+4]>=253&&bgra[i+5]>=253&&bgra[i+6]>=253&&bgra[i+7]==255,"limited white");
    }
    for(std::size_t i=16;i<bgra.size();++i)check(bgra[i]==0x5a,"caller canary no padded pixel");
    bgra.fill(0x5a);
    check(!convertNv12(coded.data(),coded.size()-1,4,2,4,2,2,ColorMatrix::Bt709,
        ColorRange::Limited,bgra.data(),16),"truncated surface");
    check(!convertNv12(coded.data(),coded.size(),4,2,4,2,2,ColorMatrix::Bt709,
        ColorRange::Limited,bgra.data(),15),"short caller buffer");
    for(auto b:bgra)check(b==0x5a,"reject before pixel write");
    // Actual exported DLL functions: fail at boundary before creating any
    // MF/WASAPI/source/session on invalid input. No mock media or clock.
    void* session=reinterpret_cast<void*>(static_cast<std::uintptr_t>(1));
    check(FAILED(R7Open(nullptr,&good,&session))&&session==nullptr,"open failure nulls handle");
    R7TickResult result{};result.size=sizeof(result);result.version=R7_ABI_VERSION;
    check(FAILED(R7Tick(nullptr,bgra.data(),16,&result)),"tick without session");
    check(FAILED(R7SetPaused(nullptr,1))&&FAILED(R7SetMuted(nullptr,0)),"commands without session");
    check(FAILED(R7Close(nullptr)),"close without session");
    // Exact production snapshot store: no devices, paths, media or fabricated
    // successful decode. Unavailable or stale failure data is never exposed.
    auto empty=emptyFailureSnapshot();
    check(empty.size==224 && empty.version==1 && empty.stage==0 && empty.status==0
          && empty.paddingFrames==UINT32_MAX && empty.pcmFirstPts==-1 &&
          empty.lastVideoPts==-1 && empty.rawClockTicks==-1 && empty.duration==-1,
          "unknown snapshot starts with explicit sentinels");
    FailureSnapshotStore failures;
    auto captured=empty;captured.stage=99;captured.decodedPcm=9;
    check(FAILED(failures.copyTo(&captured)) && captured.stage==0 && captured.decodedPcm==0
          && captured.paddingFrames==UINT32_MAX,"no stale snapshot without a first failure");
    auto first=empty; first.stage=R7_FAILURE_PCM_DURATION; first.flags=64u|512u;
    first.audioReads=17;first.audioInputs=16;first.audioOutputs=15;
    first.decodedPcm=1024;first.submittedPcm=640;first.maxPcm=768;
    first.lastPcmPts=98765;first.lastPcmDuration=213333;first.paddingFrames=32;
    failures.remember(first,E_INVALIDARG);
    auto second=empty;second.stage=R7_FAILURE_TERMINAL_COVERAGE;second.decodedPcm=999;
    failures.remember(second,E_ABORT);
    captured=empty;
    check(failures.copyTo(&captured)==S_OK && captured.stage==R7_FAILURE_PCM_DURATION
          && captured.status==static_cast<std::uint32_t>(E_INVALIDARG) &&
          captured.audioReads==17 && captured.audioInputs==16 && captured.audioOutputs==15 &&
          captured.decodedPcm==1024 && captured.submittedPcm==640 && captured.maxPcm==768 &&
          captured.lastPcmPts==98765 && captured.lastPcmDuration==213333 &&
          captured.paddingFrames==32 && captured.flags==(64u|512u),
          "first actual numeric failure survives later errors and cleanup");
    captured=empty;captured.version=UINT32_MAX;captured.stage=42;
    check(FAILED(failures.copyTo(&captured)) && captured.stage==42 &&
          captured.version==UINT32_MAX,"malformed output ABI untouched");
    check(FAILED(failures.copyTo(nullptr)),"null snapshot destination rejected");
    // Actual export must never synthesize success or disclose another session.
    captured=empty;captured.stage=42;captured.decodedPcm=99;
    check(FAILED(R7GetFailureSnapshot(nullptr,&captured)) && captured.stage==0 &&
          captured.decodedPcm==0,"no snapshot for null session and no stale data");
    captured=empty;captured.stage=42;captured.decodedPcm=99;
    check(FAILED(R7GetFailureSnapshot(reinterpret_cast<void*>(static_cast<std::uintptr_t>(1)),&captured))
          && captured.stage==0 && captured.decodedPcm==0,"stale token no snapshot");
    captured=empty;captured.size=223;captured.stage=42;
    check(FAILED(R7GetFailureSnapshot(nullptr,&captured)) && captured.size==223 && captured.stage==42,
          "wrong snapshot size rejected before write");
    check(FAILED(R7GetFailureSnapshot(nullptr,nullptr)),"null snapshot destination rejected");
    std::puts("R7_NATIVE_FAILURE_SNAPSHOT_TESTS=PASS; FIRST_FAILURE_PRESERVED; NO_MEDIA_DEVICE");
    std::puts("R7_NATIVE_CONTRACT_TESTS=PASS; NO_MEDIA_DEVICE; NO_PRODUCT_INSTALL");
    return 0;
}
