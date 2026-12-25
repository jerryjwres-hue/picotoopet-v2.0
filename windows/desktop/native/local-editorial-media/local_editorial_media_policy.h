// Exact production numeric policy; also exercised independently without media/device.
#pragma once
#include "local_editorial_media.h"
#include <algorithm>
#include <cstdint>
#include <cstddef>
#include <limits>

namespace r7 {
// Pure numeric first-failure store, used by the actual Session and tests.
// No probing or recovery here; diagnostics can never turn a failure into success.
inline R7FailureSnapshot emptyFailureSnapshot() noexcept {
    R7FailureSnapshot result{};
    result.size=static_cast<std::uint32_t>(sizeof(result));result.version=R7_ABI_VERSION;
    result.paddingFrames=UINT32_MAX;
    result.pcmFirstPts=result.lastPcmPts=result.lastPcmDuration=result.mediaAudioOrigin=
        result.rawVideoOrigin=result.lastVideoPts=result.lastCompressedVideoPts=
        result.clockPts=result.rawClockTicks=result.duration=-1;
    return result;
}
inline bool validFailureDestination(const R7FailureSnapshot* result) noexcept {
    return result&&result->size==sizeof(R7FailureSnapshot)&&result->version==R7_ABI_VERSION;
}
class FailureSnapshotStore {
    R7FailureSnapshot first_=emptyFailureSnapshot();
    bool available_=false;
public:
    void remember(const R7FailureSnapshot& measured,HRESULT status) noexcept {
        if(available_||SUCCEEDED(status)||!measured.stage)return;
        first_=measured;
        first_.size=static_cast<std::uint32_t>(sizeof(first_));first_.version=R7_ABI_VERSION;
        first_.status=static_cast<std::uint32_t>(status);available_=true;
    }
    HRESULT copyTo(R7FailureSnapshot* result) const noexcept {
        if(!validFailureDestination(result))return E_INVALIDARG;
        *result=emptyFailureSnapshot();
        if(!available_)return HRESULT_FROM_WIN32(ERROR_NOT_READY);
        *result=first_;return S_OK;
    }
};
constexpr std::uint64_t kMaxSnapshotBytes=128ull*1024*1024,kMaxBgraBytes=32ull*1024*1024;
constexpr std::uint32_t kMaxBufferedVideoFrames=2u,kMaxPcmSeconds=2u;
constexpr std::int64_t kTicks=10000000;
constexpr std::int64_t kMaxDuration=600*kTicks;
constexpr std::uint32_t align16(std::uint32_t n){return (n+15u)&~15u;}
constexpr std::uint32_t align256(std::uint32_t n){return (n+255u)&~255u;}
constexpr std::uint32_t frameBytes(std::uint32_t w,std::uint32_t h) {
    if(w<2||h<2||w>4096||h>4096||(w&1u)||(h&1u))return 0;
    const auto n=static_cast<std::uint64_t>(w)*h*4;
    return n<=kMaxBgraBytes?static_cast<std::uint32_t>(n):0;
}
constexpr bool validFacts(const R7Facts& f) {
    return f.size==sizeof(R7Facts)&&f.version==R7_ABI_VERSION&&
        f.bytes>0&&f.bytes<=kMaxSnapshotBytes&&f.duration100ns>0&&f.duration100ns<=kMaxDuration&&
        frameBytes(f.width,f.height)>0&&f.rate>=8000&&f.rate<=48000&&(f.channels==1||f.channels==2);
}
constexpr bool allowedGeometry(std::uint32_t w,std::uint32_t h,std::uint32_t visibleW,std::uint32_t visibleH,
                                bool minimumPresent,bool minimumExact) {
    if(!frameBytes(visibleW,visibleH)||w>4096||h>4096)return false;
    if(w==visibleW&&h==visibleH)return !minimumPresent||minimumExact;
    return w==align16(visibleW)&&h==align16(visibleH)&&
        (w>visibleW||h>visibleH)&&minimumPresent&&minimumExact;
}
constexpr std::int64_t clockTicks(std::uint64_t position,std::uint64_t frequency) {
    // Actual clock units are device-specific. Bound quotient and remainder
    // before multiplication; no wall-clock fallback, no invented time.
    if(frequency==0||frequency>1000000000000ull||position/frequency>602u)return -1;
    const auto whole=position/frequency;
    const auto rest=position%frequency;
    const auto ticks=whole*static_cast<std::uint64_t>(kTicks)+
        (rest*static_cast<std::uint64_t>(kTicks)+frequency/2)/frequency;
    return ticks<=static_cast<std::uint64_t>(kMaxDuration+2*kTicks)?static_cast<std::int64_t>(ticks):-1;
}
constexpr bool validCfrRate(std::uint32_t num,std::uint32_t den){
    return num>0&&num<=1000000&&den>0&&den<=1000000&&num>=den&&
        static_cast<std::uint64_t>(num)<=120ull*den;
}
constexpr std::int64_t cfrFrameTicks(std::uint32_t index,std::uint32_t num,std::uint32_t den){
    if(index>12000||!validCfrRate(num,den))return -1;
    return static_cast<std::int64_t>((static_cast<std::uint64_t>(index)*kTicks*den+num/2)/num);
}
constexpr std::uint32_t expectedCfrFrames(std::int64_t duration,std::uint32_t num,std::uint32_t den){
    if(duration<=0||duration>kMaxDuration||!validCfrRate(num,den))return 0;
    const auto divisor=static_cast<std::uint64_t>(kTicks)*den;
    const auto count=(static_cast<std::uint64_t>(duration)*num+divisor/2)/divisor;
    if(!count||count>12000)return 0;
    const auto end=cfrFrameTicks(static_cast<std::uint32_t>(count),num,den);
    // Ordinary movie timescale rounding of at most 1ms. No acceptance of a
    // duration that cannot describe an integral, complete CFR sample count.
    return end>=duration-10000&&end<=duration+10000?static_cast<std::uint32_t>(count):0;
}
constexpr std::int64_t pcmPacketTicks(std::uint32_t count,std::uint32_t rate){
    if(rate<8000||rate>48000||count>8192)return -1;
    return static_cast<std::int64_t>((static_cast<std::uint64_t>(count)*kTicks+rate/2)/rate);
}
constexpr bool pcmDeclaredDurationOk(std::int64_t declared,std::uint32_t total,std::uint32_t kept,
                                      bool trimmedEdge,std::uint32_t rate){
    const auto full=pcmPacketTicks(total,rate);
    if(full<0||total==0||kept>total||declared< -1||declared>2*kTicks)return false;
    if(declared==-1)return true; // decoder supplied no duration; actual count/PTS still checked
    const auto tolerance=(kTicks+rate-1)/rate;
    if(declared>=full-tolerance&&declared<=full+tolerance)return true;
    if(!trimmedEdge||kept==0||kept>=total)return false;
    const auto trimmed=pcmPacketTicks(kept,rate);
    return trimmed>=0&&declared>=trimmed-tolerance&&declared<=trimmed+tolerance;
}
// This is not an expanded playback range. Strict MP4 admission allows only
// ordinary AAC-LC 1024-sample frames and bounded priming/trailing edits.
// The decoder may emit one final, real out-of-edit packet while draining.
// Inspect it only after the entire selected interval was actually submitted
// and the preceding AAC packet was partially trimmed. Never enqueue it.
struct AacDrainSuffixContext {
    std::uint32_t rate=0;
    std::int64_t duration=0,pcmFirst=0,mediaOrigin=0;
    std::uint64_t decoded=0,skipped=0,maximum=0,submitted=0;
    std::uint32_t pending=0,inputs=0,outputs=0;
    bool originKnown=false,trimmedTail=false,sourceEof=false,draining=false,alreadyDiscarded=false;
};
constexpr std::uint32_t kAacLcFrameSamples=1024u;
constexpr bool aacDrainSuffixPtsAllowed(const AacDrainSuffixContext& c,std::int64_t pts){
    if((c.rate!=44100u&&c.rate!=48000u)||c.duration<=0||c.duration>kMaxDuration||
       !c.originKnown||!c.trimmedTail||!c.sourceEof||!c.draining||c.alreadyDiscarded||
       c.pending||!c.maximum||c.submitted!=c.maximum||c.inputs>100000u||
       !c.outputs||c.outputs>=100000u||c.inputs!=c.outputs+1u)return false;
    const auto tolerance=(kTicks+c.rate-1)/c.rate;
    if(c.pcmFirst< -2*kTicks||c.pcmFirst>tolerance||c.mediaOrigin<0||c.mediaOrigin>tolerance||
       c.mediaOrigin>=c.duration||c.skipped>2ull*c.rate||
       c.decoded>static_cast<std::uint64_t>(c.rate)*604u-kAacLcFrameSamples||
       c.decoded!=static_cast<std::uint64_t>(c.outputs)*kAacLcFrameSamples||
       c.skipped>c.decoded||c.maximum>c.decoded-c.skipped)return false;
    // Preserves the already verified edit and its exact retained PCM count.
    const auto skip=c.pcmFirst<0?static_cast<std::uint64_t>((-c.pcmFirst*c.rate+kTicks-1)/kTicks):0u;
    if(c.skipped!=skip)return false;
    const auto skipTicks=static_cast<std::int64_t>((skip*static_cast<std::uint64_t>(kTicks)+c.rate/2)/c.rate);
    const auto max=static_cast<std::uint64_t>((c.duration-c.mediaOrigin)*c.rate/kTicks);
    if(c.pcmFirst+skipTicks!=c.mediaOrigin||c.maximum!=max)return false;
    // Exactly one earlier partial tail and at most one additional full AAC
    // frame, not an arbitrary extra decoder output (total excess <= 2047).
    const auto excess=c.decoded-c.skipped-c.maximum;
    if(!excess||excess>=kAacLcFrameSamples)return false;
    const auto packetTicks=pcmPacketTicks(kAacLcFrameSamples,c.rate);
    if(packetTicks<=0||pts<=c.duration||pts>c.duration+packetTicks)return false;
    const auto expected=c.pcmFirst+static_cast<std::int64_t>(
        (c.decoded*static_cast<std::uint64_t>(kTicks)+c.rate/2)/c.rate);
    return pts>=expected-tolerance&&pts<=expected+tolerance;
}
constexpr bool aacDrainSuffixPacketAllowed(const AacDrainSuffixContext& c,std::int64_t pts,
    std::uint32_t count,std::int64_t declared,std::int64_t lastInputDuration){
    if(!aacDrainSuffixPtsAllowed(c,pts)||count!=kAacLcFrameSamples)return false;
    // Codec duration may be omitted, or match the whole actual decoded AAC
    // frame as before. A shorter declaration is only accepted when tied to
    // the actual final successfully accepted compressed sample's duration.
    if(pcmDeclaredDurationOk(declared,count,count,false,c.rate))return true;
    const auto full=pcmPacketTicks(count,c.rate);
    if(lastInputDuration<=0||lastInputDuration>=full||declared<=0||
       declared>full||declared<lastInputDuration-1||declared>lastInputDuration+1)return false;
    const auto n=static_cast<std::uint32_t>((lastInputDuration*c.rate+kTicks/2)/kTicks);
    const auto rounded=pcmPacketTicks(n,c.rate);
    return n>0&&n<count&&rounded>=0&&lastInputDuration>=rounded-1&&
        lastInputDuration<=rounded+1&&pcmDeclaredDurationOk(declared,count,n,true,c.rate);
}
constexpr bool dueFrame(std::int64_t pts,std::int64_t clock){return pts>=0&&clock>=0&&pts<=clock;}
constexpr bool validPcmQueue(std::uint32_t rate,std::uint64_t frames){
    return rate>=8000&&rate<=48000&&frames<=static_cast<std::uint64_t>(rate)*kMaxPcmSeconds;
}
enum class ColorMatrix {Bt601,Bt709};
enum class ColorRange {Limited,Full};
inline std::uint8_t channel(int n) {
    return static_cast<std::uint8_t>(std::clamp(n,0,255));
}
inline bool convertNv12(const std::uint8_t* src,std::size_t readable,std::uint32_t codedW,
                        std::uint32_t codedH,std::uint32_t pitch,std::uint32_t activeW,
                        std::uint32_t activeH,ColorMatrix matrix,ColorRange range,
                        std::uint8_t* dst,std::size_t capacity) {
    const auto size=frameBytes(activeW,activeH);
    if(!src||!dst||!size||capacity<size||codedW<activeW||codedH<activeH||codedW>4096||
       codedH>4096||(codedW&1u)||(codedH&1u)||pitch<codedW||pitch>align256(codedW)||
       (matrix!=ColorMatrix::Bt601&&matrix!=ColorMatrix::Bt709)||
       (range!=ColorRange::Limited&&range!=ColorRange::Full))return false;
    const auto ybytes=static_cast<std::size_t>(pitch)*codedH;
    const auto total=ybytes+ybytes/2;
    if(total>kMaxBgraBytes||readable<total)return false;
    const bool bt709=matrix==ColorMatrix::Bt709,limited=range==ColorRange::Limited;
    for(std::uint32_t y=0;y<activeH;++y) {
        const auto* yr=src+static_cast<std::size_t>(y)*pitch;
        const auto* uv=src+ybytes+static_cast<std::size_t>(y/2)*pitch;
        auto* out=dst+static_cast<std::size_t>(y)*activeW*4;
        for(std::uint32_t x=0;x<activeW;++x){
            const auto c=static_cast<int>(yr[x])-(limited?16:0);
            const auto d=static_cast<int>(uv[x&~1u])-128;
            const auto e=static_cast<int>(uv[(x&~1u)+1])-128;
            const auto l=(limited?298:256)*c;
            const auto rr=(limited?(bt709?459:409):(bt709?403:359))*e;
            const auto gg=(limited?(bt709?55:100):(bt709?48:88))*d+
                          (limited?(bt709?136:208):(bt709?120:183))*e;
            const auto bb=(limited?(bt709?541:516):(bt709?475:454))*d;
            *out++=channel((l+bb+128)/256);
            *out++=channel((l-gg+128)/256);
            *out++=channel((l+rr+128)/256);
            *out++=255;
        }
    }
    return true;
}
} // namespace r7
