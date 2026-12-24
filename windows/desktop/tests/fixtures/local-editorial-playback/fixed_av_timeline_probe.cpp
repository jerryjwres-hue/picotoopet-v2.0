// Test-only first-party in-process DLL. No path, URL, device output, audio file,
// speaker playback, process launch, network, generic resolver or shipped product.
// Host must use real admitted immutable snapshot's read-only COM IStream.
#include "r6_fixed_source_helpers.inc"
#include <cstddef>
#include <string>

namespace {
constexpr GUID kAacDecoder{0x32d186a7,0x218f,0x4c75,{0x88,0x76,0xdd,0x77,0x27,0x3a,0x89,0x99}};
constexpr std::uint32_t kAbiVersion=1;
constexpr std::int64_t kTicks=10000000;
constexpr DWORD kAnyStream=static_cast<DWORD>(MF_SOURCE_READER_ANY_STREAM);
constexpr DWORD kAllStreams=static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS);
constexpr std::uint64_t kMaxBytes=128ull*1024*1024;
struct Facts {
    std::uint32_t size,version;
    std::uint64_t bytes;
    std::int64_t duration;
    std::uint32_t width,height,rate,channels;
};
struct Result {
    std::uint32_t size,version,status,audioPackets,videoFrames,rate,channels,reserved;
    std::int64_t pcmFrames,audioFirst,audioEnd,videoFirst,videoLast,pairPts,pairAudioIndex,pairError;
    char stage[96];
};
static_assert(sizeof(Facts)==40 && offsetof(Facts,duration)==16);
static_assert(sizeof(Result)==192 && offsetof(Result,pcmFrames)==32 && offsetof(Result,stage)==96);

constexpr std::int64_t abs64(std::int64_t n) {return n<0?-n:n;}
constexpr std::int64_t samplesToTicks(std::int64_t n,std::uint32_t rate) {
    return (n*kTicks+rate/2)/rate;
}
struct ClockPair {bool valid=false;std::int64_t index=-1,error=-1;};
constexpr ClockPair pairVideoToPcm(std::int64_t pcmOrigin,std::int64_t count,
                                  std::uint32_t rate,std::int64_t videoPts) {
    // Bound first, before any multiplication/subtraction. No generated samples:
    // only a position in the actually decoded finite PCM interval can be returned.
    if(rate<8000||rate>48000||count<=0||count>static_cast<std::int64_t>(rate)*2||
       pcmOrigin< -2*kTicks||pcmOrigin>600*kTicks||videoPts<0||videoPts>600*kTicks||
       videoPts<pcmOrigin)return {};
    const auto delta=videoPts-pcmOrigin;
    if(delta>samplesToTicks(count,rate))return {};
    const auto index=(delta*rate+kTicks/2)/kTicks;
    if(index<0||index>=count)return {};
    const auto error=abs64(delta-samplesToTicks(index,rate));
    if(error>(kTicks+rate-1)/rate)return {};
    return {true,index,error};
}
// Pure arithmetic (no audio created or played; no device clock claim).
static_assert(pairVideoToPcm(0,9600,48000,1000000).index==4800);
static_assert(pairVideoToPcm(-213333,9600,48000,0).index==1024);
static_assert(!pairVideoToPcm(0,9600,48000,3000000).valid);
static_assert(!pairVideoToPcm(1000000,9600,48000,0).valid);
static_assert(!pairVideoToPcm(0,9600,0,0).valid);

void requireFacts(const Facts& f) {
    require(f.size==sizeof(Facts)&&f.version==kAbiVersion,"AV_PROBE_FACTS_ABI_MISMATCH");
    require(f.bytes>0&&f.bytes<=kMaxBytes&&f.duration>0&&f.duration<=600*kTicks,
            "AV_PROBE_ADMITTED_BYTE_DURATION_LIMIT");
    require(f.width>=48&&f.height>=48&&f.width<=4096&&f.height<=4096&&
            f.width%2==0&&f.height%2==0&&static_cast<std::uint64_t>(f.width)*f.height<=16777216ull,
            "AV_PROBE_ADMITTED_VIDEO_GEOMETRY_LIMIT");
    require((f.channels==1||f.channels==2)&&f.rate>=8000&&f.rate<=48000,"AV_PROBE_ADMITTED_AUDIO_LIMIT");
}
void verifyNativeType(IMFMediaType* type,bool audio,const Facts& f) {
    GUID major{},sub{};
    hr(type->GetGUID(MF_MT_MAJOR_TYPE,&major),"NATIVE_MEDIA_MAJOR_TYPE_FAILED");
    hr(type->GetGUID(MF_MT_SUBTYPE,&sub),"NATIVE_MEDIA_SUBTYPE_FAILED");
    if(audio) {
        require(major==MFMediaType_Audio&&sub==MFAudioFormat_AAC,"NATIVE_NOT_FIXED_MP4_AAC");
        UINT32 rate{},channels{},payload{};
        hr(type->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND,&rate),"NATIVE_AAC_RATE_FAILED");
        hr(type->GetUINT32(MF_MT_AUDIO_NUM_CHANNELS,&channels),"NATIVE_AAC_CHANNELS_FAILED");
        require(rate==f.rate&&channels==f.channels,"NATIVE_AAC_ADMISSION_MISMATCH");
        const auto pt=type->GetUINT32(MF_MT_AAC_PAYLOAD_TYPE,&payload);
        require((pt==MF_E_ATTRIBUTENOTFOUND)||(SUCCEEDED(pt)&&payload==0),"NATIVE_AAC_RAW_PAYLOAD_ONLY");
        UINT32 size{};
        hr(type->GetBlobSize(MF_MT_USER_DATA,&size),"NATIVE_AAC_CONFIG_MISSING");
        require(size>=14&&size<=76,"NATIVE_AAC_CONFIG_SIZE_LIMIT");
        Bytes config(size);UINT32 actual{};
        hr(type->GetBlob(MF_MT_USER_DATA,config.data(),size,&actual),"NATIVE_AAC_CONFIG_READ_FAILED");
        require(actual==size,"NATIVE_AAC_CONFIG_READ_INCOMPLETE");
        // MP4 source provides 12-byte HEAACWAVEINFO suffix then ASC. Structural
        // admission already rejects SBR/PS, DRM, transport and unsupported config.
        constexpr std::uint32_t rates[]{96000,88200,64000,48000,44100,32000,24000,22050,16000,12000,11025,8000,7350};
        const unsigned obj=config[12]>>3;
        const unsigned index=((config[12]&7u)<<1)|(config[13]>>7);
        const unsigned channelConfig=(config[13]>>3)&15u;
        require(obj==2 && index<std::size(rates) && rates[index]==f.rate && channelConfig==f.channels,
                "NATIVE_AAC_LC_ADMISSION_CONFIG_MISMATCH");
    } else {
        require(major==MFMediaType_Video&&sub==MFVideoFormat_H264,"NATIVE_NOT_FIXED_MP4_H264");
        UINT32 w{},h{};
        hr(MFGetAttributeSize(type,MF_MT_FRAME_SIZE,&w,&h),"NATIVE_H264_GEOMETRY_FAILED");
        require(w==f.width&&h==f.height,"NATIVE_H264_ADMISSION_MISMATCH");
    }
}
void setOutput(IMFTransform* mft,bool audio,const Facts& f) {
    for(DWORD i=0;i<32;++i) {
        ComPtr<IMFMediaType> t;
        const auto status=mft->GetOutputAvailableType(0,i,t.GetAddressOf());
        if(status==MF_E_NO_MORE_TYPES)break;
        hr(status,"FIXED_DECODER_OUTPUT_TYPE_ENUM_FAILED");
        GUID subtype{};
        if(FAILED(t->GetGUID(MF_MT_SUBTYPE,&subtype)))continue;
        if(audio) {
            UINT32 rate{},channels{},bits{},align{};
            if(subtype!=MFAudioFormat_PCM||
                FAILED(t->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND,&rate))||
                FAILED(t->GetUINT32(MF_MT_AUDIO_NUM_CHANNELS,&channels))||
                FAILED(t->GetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE,&bits))||
                FAILED(t->GetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT,&align))||
                rate!=f.rate||channels!=f.channels||bits!=16||align!=f.channels*2)continue;
        } else {
            UINT32 w{},h{};
            if(subtype!=MFVideoFormat_NV12||FAILED(MFGetAttributeSize(t.Get(),MF_MT_FRAME_SIZE,&w,&h))||
               w!=f.width||h!=f.height)continue;
        }
        hr(mft->SetOutputType(0,t.Get(),0),"FIXED_DECODER_OUTPUT_TYPE_SET_FAILED");
        return;
    }
    throw std::runtime_error(audio?"FIXED_AAC_PCM16_EXACT_TYPE_UNAVAILABLE":"FIXED_H264_NV12_EXACT_TYPE_UNAVAILABLE");
}
struct FrameResult {std::int64_t pts{},count{};};
bool outputFrame(IMFTransform* mft,bool audio,const Facts& f,FrameResult& r) {
    for(int change=0;change<3;++change) {
        MFT_OUTPUT_STREAM_INFO info{};
        hr(mft->GetOutputStreamInfo(0,&info),"FIXED_DECODER_OUTPUT_STREAM_INFO_FAILED");
        ComPtr<IMFSample> storage;
        if((info.dwFlags&MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)==0) {
            const DWORD limit=audio?1024u*1024u:32u*1024u*1024u;
            const DWORD minimum=audio?f.channels*2*1024:static_cast<DWORD>(static_cast<std::uint64_t>(f.width)*f.height*3/2);
            const DWORD needed=std::max<DWORD>(info.cbSize,minimum);
            require(needed>0&&needed<=limit,"FIXED_DECODER_OUTPUT_BUFFER_LIMIT");
            hr(MFCreateSample(storage.GetAddressOf()),"FIXED_DECODER_SAMPLE_ALLOC_FAILED");
            ComPtr<IMFMediaBuffer> buffer;
            if(info.cbAlignment)
                hr(MFCreateAlignedMemoryBuffer(needed,info.cbAlignment-1,buffer.GetAddressOf()),"FIXED_DECODER_ALIGNED_BUFFER_FAILED");
            else
                hr(MFCreateMemoryBuffer(needed,buffer.GetAddressOf()),"FIXED_DECODER_MEMORY_BUFFER_FAILED");
            hr(storage->AddBuffer(buffer.Get()),"FIXED_DECODER_ATTACH_BUFFER_FAILED");
        }
        MFT_OUTPUT_DATA_BUFFER out{};out.dwStreamID=0;out.pSample=storage.Get();
        DWORD flags{};
        auto status=mft->ProcessOutput(0,1,&out,&flags);
        if(out.pEvents)out.pEvents->Release();
        ComPtr<IMFSample> provided;
        if(out.pSample&&out.pSample!=storage.Get())provided.Attach(out.pSample);
        if(status==MF_E_TRANSFORM_NEED_MORE_INPUT)return false;
        if(status==MF_E_TRANSFORM_STREAM_CHANGE){setOutput(mft,audio,f);continue;}
        hr(status,"FIXED_DECODER_PROCESS_OUTPUT_FAILED");
        require(out.pSample!=nullptr,"FIXED_DECODER_OUTPUT_NULL_SAMPLE");
        hr(out.pSample->GetSampleTime(&r.pts),"FIXED_DECODER_OUTPUT_PTS_MISSING");
        DWORD length{};
        hr(out.pSample->GetTotalLength(&length),"FIXED_DECODER_OUTPUT_BYTE_LENGTH_FAILED");
        if(audio) {
            const DWORD align=f.channels*2;
            require(length>0&&length%align==0&&length/align<=8192,"FIXED_AAC_PCM16_LENGTH_UNEXPECTED");
            r.count=length/align; // actual decoded PCM sample frames, not generated/returned audio.
            require(r.pts>=-2*kTicks&&r.pts<=f.duration,"FIXED_AAC_PTS_OUT_OF_ADMITTED_INTERVAL");
            LONGLONG declared{};
            if(SUCCEEDED(out.pSample->GetSampleDuration(&declared))) {
                require(declared>=0&&abs64(declared-samplesToTicks(r.count,f.rate))<=(kTicks+f.rate-1)/f.rate,
                        "FIXED_AAC_PCM16_DURATION_MISMATCH");
            }
        } else {
            const auto required=static_cast<std::uint64_t>(f.width)*f.height*3/2;
            require(length>=required&&length<=32u*1024u*1024u,"FIXED_H264_NV12_LENGTH_UNEXPECTED");
            r.count=1;
            require(r.pts>=0&&r.pts<=f.duration,"FIXED_H264_PTS_OUT_OF_ADMITTED_INTERVAL");
        }
        return true;
    }
    throw std::runtime_error("FIXED_DECODER_FORMAT_UNSTABLE");
}
void initializeMft(IMFTransform* mft,IMFMediaType* input,bool audio,const Facts& f) {
    hr(mft->SetInputType(0,input,0),"FIXED_DECODER_INPUT_TYPE_FAILED");
    setOutput(mft,audio,f);
    hr(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0),"FIXED_DECODER_BEGIN_STREAM_FAILED");
    hr(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0),"FIXED_DECODER_START_STREAM_FAILED");
}
void endMft(IMFTransform* mft) {
    hr(mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH,0),"FIXED_DECODER_FLUSH_FAILED");
    hr(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING,0),"FIXED_DECODER_END_STREAMING_FAILED");
}

void probe(IStream* admitted,const Facts& f,Result& result) {
    requireFacts(f);
    require(admitted!=nullptr,"AV_PROBE_ADMITTED_STREAM_REQUIRED");
    STATSTG stat{};
    hr(admitted->Stat(&stat,STATFLAG_NONAME),"AV_PROBE_IMMUTABLE_STREAM_STAT_FAILED");
    const bool unnamed=stat.pwcsName==nullptr;
    if(stat.pwcsName)CoTaskMemFree(stat.pwcsName);
    require(unnamed&&stat.type==STGTY_STREAM&&stat.cbSize.QuadPart==f.bytes&&(stat.grfMode&3u)==STGM_READ,
            "AV_PROBE_IMMUTABLE_STREAM_IDENTITY_MISMATCH");
    LARGE_INTEGER offset{};
    hr(admitted->Seek(offset,STREAM_SEEK_SET,nullptr),"AV_PROBE_STREAM_REWIND_FAILED");
    ComLifetime com;MfLifetime mf;
    FixedSystemModule mp4(L"mfmp4srcsnk.dll"),h264(L"msmpeg2vdec.dll"),aac(L"MSAudDecMFT.dll");
    ComPtr<IMFByteStream> stream;
    hr(MFCreateMFByteStreamOnStream(admitted,stream.GetAddressOf()),"MF_READONLY_STREAM_WRAPPER_FAILED");
    DWORD caps{};QWORD length{};
    hr(stream->GetCapabilities(&caps),"MF_STREAM_CAPABILITIES_FAILED");
    hr(stream->GetLength(&length),"MF_STREAM_LENGTH_FAILED");
    require((caps&MFBYTESTREAM_IS_READABLE)&&(caps&MFBYTESTREAM_IS_SEEKABLE)&&
            !(caps&MFBYTESTREAM_IS_REMOTE)&&!(caps&MFBYTESTREAM_IS_WRITABLE)&&length==f.bytes,
            "ADMITTED_MF_STREAM_NOT_LOCAL_READONLY");
    auto handler=mp4.create<IMFByteStreamHandler>(kMp4Handler);
    auto source=openSource(handler.Get(),stream.Get());
    struct SourceShutdown{IMFMediaSource* p;~SourceShutdown(){if(p)p->Shutdown();}} cleanup{source.Get()};
    ComPtr<IMFPresentationDescriptor> desc;
    hr(source->CreatePresentationDescriptor(desc.GetAddressOf()),"MP4_PRESENTATION_DESCRIPTOR_FAILED");
    DWORD tracks{};
    hr(desc->GetStreamDescriptorCount(&tracks),"MP4_TRACK_COUNT_FAILED");
    require(tracks==2,"AV_PROBE_EXPECTS_EXACT_VIDEO_AND_AUDIO_TRACKS");
    ComPtr<IMFAttributes> attrs;
    hr(MFCreateAttributes(attrs.GetAddressOf(),3),"SOURCE_READER_ATTRIBUTES_FAILED");
    hr(attrs->SetUINT32(MF_READWRITE_DISABLE_CONVERTERS,TRUE),"SOURCE_READER_DISABLE_CONVERTERS_FAILED");
    hr(attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS,FALSE),"SOURCE_READER_DISABLE_HARDWARE_TRANSFORMS_FAILED");
    hr(attrs->SetUINT32(MF_SOURCE_READER_DISCONNECT_MEDIASOURCE_ON_SHUTDOWN,TRUE),"SOURCE_READER_OWNERSHIP_FAILED");
    ComPtr<IMFSourceReader> reader;
    hr(MFCreateSourceReaderFromMediaSource(source.Get(),attrs.Get(),reader.GetAddressOf()),"FIXED_SOURCE_READER_FAILED");
    DWORD audioIndex=UINT32_MAX,videoIndex=UINT32_MAX;
    ComPtr<IMFMediaType> audioNative,videoNative;
    for(DWORD i=0;i<tracks;++i) {
        BOOL selected{};
        ComPtr<IMFStreamDescriptor> sd;
        hr(desc->GetStreamDescriptorByIndex(i,&selected,sd.GetAddressOf()),"MP4_STREAM_DESCRIPTOR_FAILED");
        ComPtr<IMFMediaTypeHandler> handlerType;
        hr(sd->GetMediaTypeHandler(handlerType.GetAddressOf()),"MP4_STREAM_TYPE_HANDLER_FAILED");
        GUID descriptorMajor{};
        hr(handlerType->GetMajorType(&descriptorMajor),"MP4_STREAM_MAJOR_TYPE_FAILED");
        ComPtr<IMFMediaType> native;
        hr(reader->GetNativeMediaType(i,0,native.GetAddressOf()),"FIXED_NATIVE_SOURCE_TYPE_FAILED");
        if(descriptorMajor==MFMediaType_Audio&&audioIndex==UINT32_MAX){verifyNativeType(native.Get(),true,f);audioIndex=i;audioNative=native;}
        else if(descriptorMajor==MFMediaType_Video&&videoIndex==UINT32_MAX){verifyNativeType(native.Get(),false,f);videoIndex=i;videoNative=native;}
        else throw std::runtime_error("MP4_ADMITTED_TRACK_KIND_MISMATCH");
    }
    require(audioIndex!=UINT32_MAX&&videoIndex!=UINT32_MAX,"MP4_TRACK_MAPPING_FAILED");
    hr(reader->SetStreamSelection(kAllStreams,FALSE),"SOURCE_READER_CLEAR_SELECTION_FAILED");
    hr(reader->SetStreamSelection(audioIndex,TRUE),"SOURCE_READER_SELECT_AUDIO_FAILED");
    hr(reader->SetStreamSelection(videoIndex,TRUE),"SOURCE_READER_SELECT_VIDEO_FAILED");
    hr(reader->SetCurrentMediaType(audioIndex,nullptr,audioNative.Get()),"SOURCE_READER_COMPRESSED_AAC_TYPE_FAILED");
    hr(reader->SetCurrentMediaType(videoIndex,nullptr,videoNative.Get()),"SOURCE_READER_COMPRESSED_H264_TYPE_FAILED");
    ComPtr<IMFMediaType> actualAudio,actualVideo;
    hr(reader->GetCurrentMediaType(audioIndex,actualAudio.GetAddressOf()),"SOURCE_READER_AUDIO_CURRENT_TYPE_FAILED");
    hr(reader->GetCurrentMediaType(videoIndex,actualVideo.GetAddressOf()),"SOURCE_READER_VIDEO_CURRENT_TYPE_FAILED");
    verifyNativeType(actualAudio.Get(),true,f);verifyNativeType(actualVideo.Get(),false,f);
    auto audioMft=aac.create<IMFTransform>(kAacDecoder);
    auto videoMft=h264.create<IMFTransform>(kH264Decoder);
    initializeMft(audioMft.Get(),actualAudio.Get(),true,f);
    initializeMft(videoMft.Get(),actualVideo.Get(),false,f);
    std::vector<std::int64_t> videoPts;
    result.rate=f.rate;result.channels=f.channels;
    const auto started=GetTickCount64();
    auto drain=[&](IMFTransform* mft,bool audio) {
        for(int attempt=0;attempt<16;++attempt) {
            FrameResult frame{};
            if(!outputFrame(mft,audio,f,frame))return;
            if(audio) {
                require(result.audioPackets<64&&result.pcmFrames+frame.count<=static_cast<std::int64_t>(f.rate)*2,
                        "AV_PROBE_PCM_PREFIX_BOUND");
                if(result.audioPackets==0)result.audioFirst=frame.pts;
                const auto expected=result.audioFirst+samplesToTicks(result.pcmFrames,f.rate);
                require(abs64(frame.pts-expected)<=(kTicks+f.rate-1)/f.rate,
                        "ACTUAL_AAC_PCM_TIMELINE_GAP_OR_OVERLAP");
                result.pcmFrames+=frame.count;result.audioPackets++;
                result.audioEnd=result.audioFirst+samplesToTicks(result.pcmFrames,f.rate);
            } else {
                require(videoPts.size()<64&&(videoPts.empty()||frame.pts>videoPts.back()),
                        "ACTUAL_H264_PTS_ORDER_OR_BOUND");
                videoPts.push_back(frame.pts);result.videoFrames=static_cast<std::uint32_t>(videoPts.size());
                result.videoFirst=videoPts.front();result.videoLast=videoPts.back();
            }
        }
        throw std::runtime_error("FIXED_DECODER_BOUNDED_DRAIN_EXCEEDED");
    };
    ClockPair pair{};
    for(int i=0;i<128&&GetTickCount64()-started<10000;++i) {
        DWORD index{},flags{};LONGLONG readerPts{};
        ComPtr<IMFSample> sample;
        hr(reader->ReadSample(kAnyStream,0,&index,&flags,&readerPts,sample.GetAddressOf()),"COMPRESSED_AV_READ_FAILED");
        require((flags&(MF_SOURCE_READERF_ERROR|MF_SOURCE_READERF_NATIVEMEDIATYPECHANGED|
                        MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED|MF_SOURCE_READERF_STREAMTICK))==0,
                "COMPRESSED_AV_UNEXPECTED_EVENT");
        if(sample) {
            require(index==audioIndex||index==videoIndex,"COMPRESSED_AV_UNKNOWN_STREAM");
            const bool audio=index==audioIndex;
            auto mft=audio?audioMft.Get():videoMft.Get();
            auto status=mft->ProcessInput(0,sample.Get(),0);
            if(status==MF_E_NOTACCEPTING){drain(mft,audio);status=mft->ProcessInput(0,sample.Get(),0);}
            hr(status,"FIXED_AV_PROCESS_INPUT_FAILED");drain(mft,audio);
        }
        if(flags&MF_SOURCE_READERF_ENDOFSTREAM)break;
        if(result.audioPackets>=3&&result.pcmFrames>=static_cast<std::int64_t>(f.rate)/5&&videoPts.size()>=2) {
            for(const auto v:videoPts) {
                pair=pairVideoToPcm(result.audioFirst,result.pcmFrames,f.rate,v);
                if(pair.valid){result.pairPts=v;result.pairAudioIndex=pair.index;result.pairError=pair.error;break;}
            }
            if(pair.valid)break;
        }
    }
    require(result.audioPackets>=3&&result.pcmFrames>=static_cast<std::int64_t>(f.rate)/5&&
            result.videoFrames>=2&&pair.valid,"ACTUAL_PCM_AND_H264_TIMELINE_PAIR_NOT_PROVEN");
    endMft(audioMft.Get());endMft(videoMft.Get());
    audioMft.Reset();videoMft.Reset();reader.Reset();
    hr(source->Shutdown(),"FIXED_AV_SOURCE_SHUTDOWN_FAILED");cleanup.p=nullptr;
    source.Reset();stream.Reset();
}
void stage(Result& r,const char* label) noexcept {
    if(!label)return;
    const auto length=std::min<std::size_t>(std::strlen(label),std::size(r.stage)-1);
    std::memcpy(r.stage,label,length);r.stage[length]=0;
}
}
// This ABI has no path, audio bytes, device, speaker or media session argument.
// Managed test-only harness must require an actual verified project snapshot.
extern "C" __declspec(dllexport) HRESULT __stdcall R6ProbeFixedAvTimeline(
    IStream* admitted,const Facts* facts,Result* result) noexcept {
    if(!facts||!result||result->size!=sizeof(Result)||result->version!=kAbiVersion)return E_INVALIDARG;
    const auto size=result->size,version=result->version;
    *result=Result{};result->size=size;result->version=version;
    result->pairAudioIndex=-1;result->pairError=-1;
    try {
        probe(admitted,*facts,*result);
        stage(*result,"ACTUAL_PCM16_AND_H264_PTS_PAIR_PROVEN_NO_DEVICE_OUTPUT");
        return S_OK;
    } catch(const std::exception& e) {
        result->status=static_cast<std::uint32_t>(E_FAIL);stage(*result,e.what());return E_FAIL;
    } catch(...) {
        result->status=static_cast<std::uint32_t>(E_UNEXPECTED);stage(*result,"AV_PROBE_UNEXPECTED_FAILURE");return E_UNEXPECTED;
    }
}
