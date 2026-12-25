// R7 first-party same-EXE offline playback. Fixed Microsoft classes only.
// No path/URL to the media source, no generic resolver, external codec,
// subprocess, production service, worker, network, file export or capture.
#define R7_LOCAL_MEDIA_BUILD
#include "local_editorial_media.h"
#include "local_editorial_media_policy.h"
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mftransform.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <audiopolicy.h>
#include <wincrypt.h>
#include <wintrust.h>
#include <softpub.h>
#include <mscat.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <deque>
#include <iterator>
#include <memory>
#include <mutex>
#include <new>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;
using namespace r7;
namespace {
constexpr GUID kMp4Handler{0x271c3902,0x6095,0x4c45,{0xa2,0x2f,0x20,0x09,0x18,0x16,0xee,0x9e}};
constexpr GUID kH264Decoder{0x62ce7e72,0x4c71,0x4d20,{0xb1,0x5d,0x45,0x28,0x31,0xa8,0x7d,0x9d}};
constexpr GUID kAacDecoder{0x32d186a7,0x218f,0x4c75,{0x88,0x76,0xdd,0x77,0x27,0x3a,0x89,0x99}};
constexpr GUID kEndpointEnumerator{0xbcde0395,0xe52f,0x467c,{0x8e,0x3d,0xc4,0x57,0x92,0x91,0x69,0x2e}};
constexpr DWORD kAllStreams=static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS);
constexpr HRESULT kUnsupported=MAKE_HRESULT(SEVERITY_ERROR,FACILITY_ITF,0x701);
constexpr HRESULT kTimeline=MAKE_HRESULT(SEVERITY_ERROR,FACILITY_ITF,0x702);
constexpr HRESULT kTrust=MAKE_HRESULT(SEVERITY_ERROR,FACILITY_ITF,0x703);
struct Failure {HRESULT code;};
struct UnresolvedOpen {}; // one quarantined pre-device lease, never repeated
void hr(HRESULT h){if(FAILED(h))throw Failure{h};}
void need(bool b,HRESULT h=kUnsupported){if(!b)throw Failure{h};}
std::int64_t discrepancy(std::int64_t a,std::int64_t b){return a>=b?a-b:b-a;}
std::int64_t samplesToTicks(std::uint64_t n,std::uint32_t rate){
    need(n<=static_cast<std::uint64_t>(rate)*604u&&rate>=8000&&rate<=48000,kTimeline);
    return static_cast<std::int64_t>((n*static_cast<std::uint64_t>(kTicks)+rate/2)/rate);
}
struct FileHandle {
    HANDLE h=INVALID_HANDLE_VALUE;
    explicit FileHandle(const std::wstring& path) {
        h=CreateFileW(path.c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,
                      FILE_ATTRIBUTE_NORMAL|FILE_FLAG_OPEN_REPARSE_POINT,nullptr);
        need(h!=INVALID_HANDLE_VALUE,kTrust);
        BY_HANDLE_FILE_INFORMATION info{};
        if(!GetFileInformationByHandle(h,&info)||
           (info.dwFileAttributes&(FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_DIRECTORY))!=0){
            CloseHandle(h);h=INVALID_HANDLE_VALUE;throw Failure{kTrust};
        }
    }
    ~FileHandle(){if(h!=INVALID_HANDLE_VALUE)CloseHandle(h);}
    FileHandle(const FileHandle&)=delete;
    FileHandle& operator=(const FileHandle&)=delete;
};
std::wstring systemPath(const wchar_t* name){
    wchar_t sys[32768]{};
    const auto len=GetSystemDirectoryW(sys,static_cast<UINT>(std::size(sys)));
    need(len>0&&len<std::size(sys),kTrust);
    return std::wstring(sys,len)+L"\\"+name;
}
HMODULE loadAbsoluteSystem(const std::wstring& path){
    HMODULE m=LoadLibraryExW(path.c_str(),nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);
    need(m!=nullptr,kTrust);
    wchar_t actual[32768]{};
    const auto n=GetModuleFileNameW(m,actual,static_cast<DWORD>(std::size(actual)));
    if(n==0||n>=std::size(actual)||_wcsicmp(actual,path.c_str())!=0){
        FreeLibrary(m);throw Failure{kTrust};
    }
    return m;
}
template<class T> T proc(HMODULE module,const char* name){
#pragma warning(push)
#pragma warning(disable:4191) // exact SDK-declared function signature only
    const auto value=reinterpret_cast<T>(GetProcAddress(module,name));
#pragma warning(pop)
    need(value!=nullptr,kTrust);return value;
}
// WinTrust is itself a fixed protected System32 module. All verification uses
// local cached trust only, neither UI nor network revocation/download.
struct TrustApi {
    HMODULE module=loadAbsoluteSystem(systemPath(L"wintrust.dll"));
    decltype(&WinVerifyTrust) verify=proc<decltype(&WinVerifyTrust)>(module,"WinVerifyTrust");
    decltype(&WTHelperProvDataFromStateData) provider=proc<decltype(&WTHelperProvDataFromStateData)>(module,"WTHelperProvDataFromStateData");
    decltype(&WTHelperGetProvSignerFromChain) signer=proc<decltype(&WTHelperGetProvSignerFromChain)>(module,"WTHelperGetProvSignerFromChain");
    decltype(&CryptCATAdminAcquireContext2) acquire=proc<decltype(&CryptCATAdminAcquireContext2)>(module,"CryptCATAdminAcquireContext2");
    decltype(&CryptCATAdminCalcHashFromFileHandle2) calc=proc<decltype(&CryptCATAdminCalcHashFromFileHandle2)>(module,"CryptCATAdminCalcHashFromFileHandle2");
    decltype(&CryptCATAdminEnumCatalogFromHash) enumerate=proc<decltype(&CryptCATAdminEnumCatalogFromHash)>(module,"CryptCATAdminEnumCatalogFromHash");
    decltype(&CryptCATCatalogInfoFromContext) info=proc<decltype(&CryptCATCatalogInfoFromContext)>(module,"CryptCATCatalogInfoFromContext");
    decltype(&CryptCATAdminReleaseCatalogContext) releaseCat=proc<decltype(&CryptCATAdminReleaseCatalogContext)>(module,"CryptCATAdminReleaseCatalogContext");
    decltype(&CryptCATAdminReleaseContext) releaseAdmin=proc<decltype(&CryptCATAdminReleaseContext)>(module,"CryptCATAdminReleaseContext");
};
TrustApi& trustApi(){static TrustApi t;return t;}
bool microsoftSigner(TrustApi& t,HANDLE state){
    auto* data=t.provider(state);
    if(!data)return false;
    auto* signer=t.signer(data,0,FALSE,0);
    if(!signer||signer->csCertChain==0||!signer->pasCertChain||!signer->pasCertChain[0].pCert)return false;
    wchar_t org[128]{};
    const auto n=CertGetNameStringW(signer->pasCertChain[0].pCert,CERT_NAME_ATTR_TYPE,0,
        const_cast<char*>(szOID_ORGANIZATION_NAME),org,static_cast<DWORD>(std::size(org)));
    return n>1&&n<=std::size(org)&&std::wcscmp(org,L"Microsoft Corporation")==0;
}
bool verifyTrust(TrustApi& t,WINTRUST_DATA& data){
    GUID action=WINTRUST_ACTION_GENERIC_VERIFY_V2;
    data.cbStruct=static_cast<DWORD>(sizeof(data));data.dwUIChoice=WTD_UI_NONE;
    data.fdwRevocationChecks=WTD_REVOKE_NONE;
    data.dwProvFlags=WTD_CACHE_ONLY_URL_RETRIEVAL|WTD_REVOCATION_CHECK_NONE;
    data.dwStateAction=WTD_STATEACTION_VERIFY;
    const LONG rc=t.verify(nullptr,&action,&data);
    const bool ok=rc==ERROR_SUCCESS&&data.hWVTStateData&&microsoftSigner(t,data.hWVTStateData);
    data.dwStateAction=WTD_STATEACTION_CLOSE;
    (void)t.verify(nullptr,&action,&data);
    return ok;
}
bool verifyCatalog(TrustApi& t,const std::wstring& path,HANDLE file){
    HCATADMIN admin{};
    if(!t.acquire(&admin,nullptr,L"SHA256",nullptr,0))return false;
    struct AdminLease {TrustApi& a;HCATADMIN h;~AdminLease(){(void)a.releaseAdmin(h,0);}} lease{t,admin};
    DWORD count=0;
    if(!t.calc(admin,file,&count,nullptr,0)||count!=32)return false;
    LARGE_INTEGER zero{};
    if(!SetFilePointerEx(file,zero,nullptr,FILE_BEGIN))return false;
    std::array<BYTE,32> hash{};
    if(!t.calc(admin,file,&count,hash.data(),0)||count!=hash.size())return false;
    HCATINFO cat=t.enumerate(admin,hash.data(),count,0,nullptr);
    if(!cat)return false;
    struct CatLease {TrustApi& a;HCATADMIN h;HCATINFO c;~CatLease(){(void)a.releaseCat(h,c,0);}} catLease{t,admin,cat};
    CATALOG_INFO ci{};ci.cbStruct=static_cast<DWORD>(sizeof(ci));
    if(!t.info(cat,&ci,0))return false;
    static constexpr wchar_t digits[]=L"0123456789ABCDEF";
    wchar_t tag[65]{};
    for(std::size_t i=0;i<hash.size();++i){tag[i*2]=digits[hash[i]>>4];tag[i*2+1]=digits[hash[i]&15u];}
    WINTRUST_CATALOG_INFO catalog{};
    catalog.cbStruct=static_cast<DWORD>(sizeof(catalog));catalog.pcwszCatalogFilePath=ci.wszCatalogFile;
    catalog.pcwszMemberTag=tag;catalog.pcwszMemberFilePath=path.c_str();catalog.hMemberFile=file;
    catalog.pbCalculatedFileHash=hash.data();catalog.cbCalculatedFileHash=count;catalog.hCatAdmin=admin;
    WINTRUST_DATA data{};data.dwUnionChoice=WTD_CHOICE_CATALOG;data.pCatalog=&catalog;
    if(!SetFilePointerEx(file,zero,nullptr,FILE_BEGIN))return false;
    return verifyTrust(t,data);
}
bool verifiedMicrosoftFile(const std::wstring& path,HANDLE file){
    auto& t=trustApi();
    if(verifyCatalog(t,path,file))return true;
    // Fully signed embedded Microsoft System32 files are also legitimate.
    LARGE_INTEGER zero{};
    if(!SetFilePointerEx(file,zero,nullptr,FILE_BEGIN))return false;
    WINTRUST_FILE_INFO info{};info.cbStruct=static_cast<DWORD>(sizeof(info));info.pcwszFilePath=path.c_str();info.hFile=file;
    WINTRUST_DATA data{};data.dwUnionChoice=WTD_CHOICE_FILE;data.pFile=&info;
    return verifyTrust(t,data);
}
struct KnownModule {const wchar_t* name;HMODULE module;};
HMODULE fixedModule(const wchar_t* name){
    // Exactly this bounded list is ever loaded. The first verified reference
    // remains mapped for process lifetime; no unload beneath COM callbacks.
    static KnownModule modules[]={
        {L"wintrust.dll",nullptr},{L"crypt32.dll",nullptr},{L"ole32.dll",nullptr},
        {L"mfplat.dll",nullptr},{L"mf.dll",nullptr},{L"mfreadwrite.dll",nullptr},
        {L"mfmp4srcsnk.dll",nullptr},{L"msmpeg2vdec.dll",nullptr},{L"MSAudDecMFT.dll",nullptr},
        {L"MMDevAPI.dll",nullptr},{L"audioses.dll",nullptr}
    };
    for(auto& entry:modules){
        if(std::wcscmp(name,entry.name)!=0)continue;
        if(entry.module)return entry.module;
        const auto path=systemPath(entry.name);FileHandle pin(path);
        need(verifiedMicrosoftFile(path,pin.h),kTrust);
        entry.module=loadAbsoluteSystem(path);
        return entry.module;
    }
    throw Failure{kTrust};
}
template<typename T> ComPtr<T> fixedClass(const wchar_t* module,REFCLSID clsid){
    using Factory=HRESULT (STDAPICALLTYPE*)(REFCLSID,REFIID,void**);
    auto get=proc<Factory>(fixedModule(module),"DllGetClassObject");
    ComPtr<IClassFactory> factory;
    hr(get(clsid,IID_PPV_ARGS(factory.GetAddressOf())));
    ComPtr<T> result;hr(factory->CreateInstance(nullptr,IID_PPV_ARGS(result.GetAddressOf())));
    return result;
}
void pinOwnModule(){
    static int anchor;
    static bool once=false;
    if(!once){
        HMODULE module{};
        need(GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_PIN,
             reinterpret_cast<LPCWSTR>(&anchor),&module)!=FALSE,kTrust);
        once=true;
    }
}
class Callback final:public IMFAsyncCallback {
    std::atomic<ULONG> refs_{1};
    HANDLE event_=CreateEventW(nullptr,TRUE,FALSE,nullptr);
    ComPtr<IMFByteStreamHandler> handler_;
    ComPtr<IUnknown> value_;
    MF_OBJECT_TYPE kind_=MF_OBJECT_INVALID;
    HRESULT status_=E_PENDING;
public:
    explicit Callback(IMFByteStreamHandler* h):handler_(h){}
    ~Callback(){if(event_)CloseHandle(event_);}
    HANDLE event()const{return event_;}
    HRESULT status()const{return status_;}
    MF_OBJECT_TYPE kind()const{return kind_;}
    IUnknown* value()const{return value_.Get();}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid,void** out) override {
        if(!out)return E_POINTER;*out=nullptr;
        if(iid!=IID_IUnknown&&iid!=__uuidof(IMFAsyncCallback))return E_NOINTERFACE;
        *out=static_cast<IMFAsyncCallback*>(this);AddRef();return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override {return ++refs_;}
    ULONG STDMETHODCALLTYPE Release() override {const ULONG n=--refs_;if(!n)delete this;return n;}
    HRESULT STDMETHODCALLTYPE GetParameters(DWORD*,DWORD*) override{return E_NOTIMPL;}
    HRESULT STDMETHODCALLTYPE Invoke(IMFAsyncResult* result) override{
        if(!result)return E_POINTER;
        status_=handler_->EndCreateObject(result,&kind_,value_.GetAddressOf());
        return SetEvent(event_)?S_OK:HRESULT_FROM_WIN32(GetLastError());
    }
};
void verifyNativeType(IMFMediaType* type,bool audio,const R7Facts& f){
    GUID major{},sub{};hr(type->GetGUID(MF_MT_MAJOR_TYPE,&major));hr(type->GetGUID(MF_MT_SUBTYPE,&sub));
    if(audio){
        need(major==MFMediaType_Audio&&sub==MFAudioFormat_AAC);
        UINT32 rate{},channels{},payload{};
        hr(type->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND,&rate));
        hr(type->GetUINT32(MF_MT_AUDIO_NUM_CHANNELS,&channels));
        need(rate==f.rate&&channels==f.channels);
        const auto pt=type->GetUINT32(MF_MT_AAC_PAYLOAD_TYPE,&payload);
        need(pt==MF_E_ATTRIBUTENOTFOUND||(SUCCEEDED(pt)&&payload==0));
        UINT32 size{};hr(type->GetBlobSize(MF_MT_USER_DATA,&size));need(size>=14&&size<=76);
        std::array<BYTE,76> config{};UINT32 actual{};
        hr(type->GetBlob(MF_MT_USER_DATA,config.data(),size,&actual));need(actual==size);
        constexpr std::uint32_t rates[]{96000,88200,64000,48000,44100,32000,24000,22050,16000,12000,11025,8000,7350};
        const auto obj=config[12]>>3;const unsigned index=((config[12]&7u)<<1)|(config[13]>>7);
        const unsigned channelConfig=(config[13]>>3)&15u;
        need(obj==2&&index<std::size(rates)&&rates[index]==f.rate&&channelConfig==f.channels);
    }else{
        need(major==MFMediaType_Video&&sub==MFVideoFormat_H264);
        UINT32 w{},h{};hr(MFGetAttributeSize(type,MF_MT_FRAME_SIZE,&w,&h));need(w==f.width&&h==f.height);
    }
}
struct Aperture {bool present=false,valid=true;MFVideoArea value{};};
Aperture readAperture(IMFMediaType* type,REFGUID key){
    Aperture a{};UINT32 size{};const auto result=type->GetBlobSize(key,&size);
    if(result==MF_E_ATTRIBUTENOTFOUND)return a;
    a.present=true;if(FAILED(result)||size!=sizeof(MFVideoArea)){a.valid=false;return a;}
    UINT32 actual{};
    a.valid=SUCCEEDED(type->GetBlob(key,reinterpret_cast<UINT8*>(&a.value),size,&actual))&&actual==sizeof(MFVideoArea);
    return a;
}
bool exactAperture(const Aperture& a,const R7Facts& f){
    return a.present&&a.valid&&a.value.OffsetX.value==0&&a.value.OffsetX.fract==0&&
        a.value.OffsetY.value==0&&a.value.OffsetY.fract==0&&a.value.Area.cx==static_cast<LONG>(f.width)&&
        a.value.Area.cy==static_cast<LONG>(f.height);
}
struct VideoLayout{
    UINT32 w{},h{},declaredStride{},effectiveStride{};
    bool stridePresent=false;
    ColorMatrix matrix=ColorMatrix::Bt709;
    ColorRange range=ColorRange::Limited;
};
bool colorField(IMFMediaType* input,IMFMediaType* output,REFGUID key,UINT32& out){
    UINT32 a{},b{};const auto ia=input->GetUINT32(key,&a),ob=output->GetUINT32(key,&b);
    if((FAILED(ia)&&ia!=MF_E_ATTRIBUTENOTFOUND)||(FAILED(ob)&&ob!=MF_E_ATTRIBUTENOTFOUND))return false;
    if(a&&b&&a!=b)return false;
    out=b?b:a;return true;
}
bool videoType(IMFMediaType* input,IMFMediaType* type,const R7Facts& f,VideoLayout& layout){
    if(FAILED(MFGetAttributeSize(type,MF_MT_FRAME_SIZE,&layout.w,&layout.h)))return false;
    const auto minimum=readAperture(type,MF_MT_MINIMUM_DISPLAY_APERTURE);
    const auto geometric=readAperture(type,MF_MT_GEOMETRIC_APERTURE);
    UINT32 stride{};
    const auto sr=type->GetUINT32(MF_MT_DEFAULT_STRIDE,&stride);
    layout.stridePresent=sr!=MF_E_ATTRIBUTENOTFOUND;layout.declaredStride=stride;
    layout.effectiveStride=layout.stridePresent?stride:layout.w;
    UINT32 panScan{};
    const auto pr=type->GetUINT32(MF_MT_PAN_SCAN_ENABLED,&panScan);
    if(!((pr==MF_E_ATTRIBUTENOTFOUND)||(SUCCEEDED(pr)&&panScan==0)))return false;
    UINT32 matrix{},range{},transfer{};
    if(!colorField(input,type,MF_MT_YUV_MATRIX,matrix)||!colorField(input,type,MF_MT_VIDEO_NOMINAL_RANGE,range)||
       !colorField(input,type,MF_MT_TRANSFER_FUNCTION,transfer))return false;
    // Only known supported SDR colour interpretation. Unknown matrix/range
    // do not silently substitute a different look or trigger another codec.
    if(matrix!=MFVideoTransferMatrix_BT709&&matrix!=MFVideoTransferMatrix_BT601)return false;
    if(range!=MFNominalRange_16_235&&range!=MFNominalRange_0_255)return false;
    if(transfer!=MFVideoTransFunc_Unknown&&transfer!=MFVideoTransFunc_709&&transfer!=MFVideoTransFunc_sRGB)return false;
    layout.matrix=matrix==MFVideoTransferMatrix_BT709?ColorMatrix::Bt709:ColorMatrix::Bt601;
    layout.range=range==MFNominalRange_16_235?ColorRange::Limited:ColorRange::Full;
    return layout.w>0&&layout.h>0&&layout.w<=4096&&layout.h<=4096&&layout.w%2==0&&layout.h%2==0&&
        (!layout.stridePresent||SUCCEEDED(sr))&&layout.effectiveStride>=layout.w&&
        layout.effectiveStride<=align256(layout.w)&&minimum.valid&&
        (!geometric.present||exactAperture(geometric,f))&&
        allowedGeometry(layout.w,layout.h,f.width,f.height,minimum.present,exactAperture(minimum,f))&&
        static_cast<std::uint64_t>(layout.effectiveStride)*layout.h*3/2<=kMaxBgraBytes;
}
bool audioType(IMFMediaType* type,const R7Facts& f){
    GUID subtype{},major{};UINT32 rate{},channels{},bits{},alignment{};
    return SUCCEEDED(type->GetGUID(MF_MT_MAJOR_TYPE,&major))&&major==MFMediaType_Audio&&
        SUCCEEDED(type->GetGUID(MF_MT_SUBTYPE,&subtype))&&subtype==MFAudioFormat_PCM&&
        SUCCEEDED(type->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND,&rate))&&rate==f.rate&&
        SUCCEEDED(type->GetUINT32(MF_MT_AUDIO_NUM_CHANNELS,&channels))&&channels==f.channels&&
        SUCCEEDED(type->GetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE,&bits))&&bits==16&&
        SUCCEEDED(type->GetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT,&alignment))&&alignment==f.channels*2;
}
struct DecodedFrame {std::int64_t pts=-1;std::vector<std::uint8_t> pixels;};
struct PcmPacket {std::int64_t pts=0,declaredDuration=-1;std::uint32_t count=0;std::vector<std::uint8_t> pcm;};
void copyVideo(IMFSample* sample,const R7Facts& f,const VideoLayout& layout,DecodedFrame& frame){
    DWORD count{};hr(sample->GetBufferCount(&count));need(count==1);
    ComPtr<IMFMediaBuffer> buffer;hr(sample->GetBufferByIndex(0,buffer.GetAddressOf()));
    const auto packed=static_cast<std::uint64_t>(layout.w)*layout.h*3/2;
    frame.pixels.resize(frameBytes(f.width,f.height));
    ComPtr<IMF2DBuffer2> twoD;
    if(SUCCEEDED(buffer.As(&twoD))){
        DWORD contiguous{};hr(twoD->GetContiguousLength(&contiguous));need(contiguous==packed);
        BYTE* scan{};BYTE* start{};LONG pitch{};DWORD available{};
        hr(twoD->Lock2DSize(MF2DBuffer_LockFlags_Read,&scan,&pitch,&start,&available));
        const auto base=reinterpret_cast<std::uintptr_t>(start),top=reinterpret_cast<std::uintptr_t>(scan);
        bool ok=false;
        if(scan&&start&&pitch>0&&static_cast<DWORD>(pitch)>=layout.w&&
           static_cast<DWORD>(pitch)<=align256(layout.w)&&available<=kMaxBgraBytes&&top>=base&&
           (!layout.stridePresent||static_cast<DWORD>(pitch)==layout.declaredStride)){
            const auto offset=top-base;
            if(offset<=available)ok=convertNv12(scan,static_cast<std::size_t>(available-offset),
                layout.w,layout.h,static_cast<DWORD>(pitch),f.width,f.height,layout.matrix,layout.range,
                frame.pixels.data(),frame.pixels.size());
        }
        hr(twoD->Unlock2D());need(ok);
    }else{
        BYTE* raw{};DWORD capacity{},length{};hr(buffer->Lock(&raw,&capacity,&length));
        const auto expected=static_cast<std::uint64_t>(layout.effectiveStride)*layout.h*3/2;
        const bool ok=raw&&length>=expected&&length<=capacity&&capacity<=kMaxBgraBytes&&
            (layout.stridePresent||length==expected)&&convertNv12(raw,length,layout.w,layout.h,
                layout.effectiveStride,f.width,f.height,layout.matrix,layout.range,frame.pixels.data(),frame.pixels.size());
        hr(buffer->Unlock());need(ok);
    }
}
void copyPcm(IMFSample* sample,const R7Facts& f,PcmPacket& packet){
    DWORD length{};hr(sample->GetTotalLength(&length));const auto align=f.channels*2;
    // Preserve the real whole-frame count even when the strict packet bound
    // rejects it. A non-integral packet has no valid frame count.
    packet.count=align&&length%align==0?length/align:0;
    need(length>0&&length%align==0&&length/align<=8192&&validPcmQueue(f.rate,length/align));
    packet.count=length/align;
    LONGLONG duration{};
    if(SUCCEEDED(sample->GetSampleDuration(&duration))){packet.declaredDuration=duration;need(duration>=0&&duration<=2*kTicks,kTimeline);}
    packet.pcm.resize(length);
    ComPtr<IMFMediaBuffer> buffer;hr(sample->ConvertToContiguousBuffer(buffer.GetAddressOf()));
    BYTE* src{};DWORD capacity{},actual{};hr(buffer->Lock(&src,&capacity,&actual));
    const bool ok=src&&actual==length&&actual<=capacity;
    if(ok)std::memcpy(packet.pcm.data(),src,length);
    hr(buffer->Unlock());need(ok);
}
class Decoder {
    R7Facts f_{};
    bool audio_=false;
    ComPtr<IMFMediaType> input_;
    ComPtr<IMFTransform> mft_;
    ComPtr<IMFSample> pending_;
    VideoLayout layout_{};
    DWORD index_=UINT32_MAX;
    unsigned reads_=0,outputs_=0,acceptedInputs_=0,stalled_=0;
    std::int64_t minVideoInputPts_=-1;
    std::int64_t lastVideoInputPts_=-1;
    std::int64_t lastAudioOutputPts_=-1,lastAudioOutputDuration_=-1;
    std::int64_t lastAcceptedAudioDuration_=-1;
    unsigned verifiedAudioInputs_=0;
    std::uint32_t lastAudioOutputCount_=0;
    std::uint32_t stage_=0,lastReaderFlags_=0;
    bool sourceEof_=false,draining_=false,done_=false;
    void setOutput(){
        for(DWORD i=0;i<32;++i){
            ComPtr<IMFMediaType> type;
            const auto status=mft_->GetOutputAvailableType(0,i,type.GetAddressOf());
            if(status==MF_E_NO_MORE_TYPES)break;hr(status);
            GUID subtype{},major{};
            if(FAILED(type->GetGUID(MF_MT_SUBTYPE,&subtype))||FAILED(type->GetGUID(MF_MT_MAJOR_TYPE,&major)))continue;
            VideoLayout candidate{};
            if(audio_?!audioType(type.Get(),f_):
                (subtype!=MFVideoFormat_NV12||major!=MFMediaType_Video||!videoType(input_.Get(),type.Get(),f_,candidate)))continue;
            hr(mft_->SetOutputType(0,type.Get(),0));
            ComPtr<IMFMediaType> actual;hr(mft_->GetOutputCurrentType(0,actual.GetAddressOf()));
            if(audio_)need(audioType(actual.Get(),f_));
            else{
                GUID as{},am{};hr(actual->GetGUID(MF_MT_SUBTYPE,&as));hr(actual->GetGUID(MF_MT_MAJOR_TYPE,&am));
                need(as==MFVideoFormat_NV12&&am==MFMediaType_Video&&videoType(input_.Get(),actual.Get(),f_,layout_));
            }
            return;
        }
        throw Failure{kUnsupported};
    }
    bool takeOutput(DecodedFrame& frame,PcmPacket& packet,const AacDrainSuffixContext* suffix){
        for(unsigned change=0;change<3;++change){
            stage_=R7_DECODER_OUTPUT_SETUP;
            MFT_OUTPUT_STREAM_INFO info{};hr(mft_->GetOutputStreamInfo(0,&info));
            ComPtr<IMFSample> storage;
            if((info.dwFlags&MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)==0){
                const DWORD minimum=audio_?f_.channels*2*1024:
                    static_cast<DWORD>(static_cast<std::uint64_t>(layout_.effectiveStride)*layout_.h*3/2);
                const DWORD needed=std::max<DWORD>(info.cbSize,minimum);
                need(needed>0&&needed<=(audio_?1024u*1024u:kMaxBgraBytes));
                hr(MFCreateSample(storage.GetAddressOf()));
                ComPtr<IMFMediaBuffer> buffer;
                if(info.cbAlignment)hr(MFCreateAlignedMemoryBuffer(needed,info.cbAlignment-1,buffer.GetAddressOf()));
                else hr(MFCreateMemoryBuffer(needed,buffer.GetAddressOf()));
                hr(storage->AddBuffer(buffer.Get()));
            }
            MFT_OUTPUT_DATA_BUFFER out{};out.pSample=storage.Get();DWORD flags{};
            stage_=R7_DECODER_OUTPUT_PROCESS;
            const auto status=mft_->ProcessOutput(0,1,&out,&flags);
            if(out.pEvents)out.pEvents->Release();
            ComPtr<IMFSample> provided;
            if(out.pSample&&out.pSample!=storage.Get())provided.Attach(out.pSample);
            if(status==MF_E_TRANSFORM_NEED_MORE_INPUT)return false;
            if(status==MF_E_TRANSFORM_STREAM_CHANGE){stage_=R7_DECODER_OUTPUT_CHANGE;setOutput();continue;}
            hr(status);need(out.pSample!=nullptr);
            stage_=R7_DECODER_PTS_COPY;
            if(audio_){lastAudioOutputPts_=lastAudioOutputDuration_=-1;lastAudioOutputCount_=0;}
            LONGLONG pts{};hr(out.pSample->GetSampleTime(&pts));
            if(audio_){
                // Cache actual latest decoder output, including an output
                // rejected before recordPcm. Do not query the decoder twice.
                lastAudioOutputPts_=pts;
                // The normal edit-bound check is unchanged. Only a proven,
                // terminal AAC drain suffix may be inspected beyond the edit;
                // it must pass the actual packet gate and is never submitted.
                const bool terminalSuffix=suffix&&sourceEof_&&draining_&&
                    suffix->duration==f_.duration100ns&&suffix->rate==f_.rate&&
                    suffix->inputs==acceptedInputs_&&suffix->inputs==verifiedAudioInputs_&&
                    suffix->outputs==outputs_&&
                    aacDrainSuffixPtsAllowed(*suffix,pts);
                need(pts>=-2*kTicks&&(pts<=f_.duration100ns||terminalSuffix),kTimeline);packet.pts=pts;
                try{copyPcm(out.pSample,f_,packet);}
                catch(...){lastAudioOutputCount_=packet.count;lastAudioOutputDuration_=packet.declaredDuration;throw;}
                lastAudioOutputCount_=packet.count;lastAudioOutputDuration_=packet.declaredDuration;
            }
            else{need(pts>=0&&pts<=f_.duration100ns+2*kTicks,kTimeline);frame.pts=pts;copyVideo(out.pSample,f_,layout_,frame);}
            ++outputs_;need(outputs_<=(audio_?100000u:12000u));return true;
        }
        throw Failure{kUnsupported};
    }
public:
    void init(IMFMediaType* input,DWORD index,bool audio,const R7Facts& facts){
        f_=facts;audio_=audio;index_=index;input_=input;
        mft_=audio?fixedClass<IMFTransform>(L"MSAudDecMFT.dll",kAacDecoder):
                    fixedClass<IMFTransform>(L"msmpeg2vdec.dll",kH264Decoder);
        hr(mft_->SetInputType(0,input,0));setOutput();
        hr(mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0));
        hr(mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0));
    }
    bool done()const{return done_;}
    unsigned acceptedInputs()const{return acceptedInputs_;}
    std::int64_t minVideoInputPts()const{return minVideoInputPts_;}
    std::int64_t lastVideoInputPts()const{return lastVideoInputPts_;}
    std::int64_t lastAudioOutputPts()const{return lastAudioOutputPts_;}
    std::int64_t lastAudioOutputDuration()const{return lastAudioOutputDuration_;}
    std::uint32_t lastAudioOutputCount()const{return lastAudioOutputCount_;}
    std::int64_t lastAcceptedAudioDuration()const{return lastAcceptedAudioDuration_;}
    unsigned verifiedAudioInputs()const{return verifiedAudioInputs_;}
    std::uint32_t stage()const{return stage_;}
    std::uint32_t lastReaderFlags()const{return lastReaderFlags_;}
    unsigned reads()const{return reads_;}
    unsigned outputs()const{return outputs_;}
    bool sourceEof()const{return sourceEof_;}
    bool draining()const{return draining_;}
    // Pump exactly one output or one input/drain advance (no unbounded loop).
    bool step(IMFSourceReader* reader,DecodedFrame& frame,PcmPacket& packet,const AacDrainSuffixContext* suffix=nullptr){
        if(done_)return false;
        if(takeOutput(frame,packet,suffix)){stalled_=0;return true;}
        if(draining_){done_=true;return false;}
        if(!pending_&&!sourceEof_){
            stage_=R7_DECODER_READ;
            need(reads_<(audio_?100001u:12001u));++reads_;
            DWORD index{},flags{};LONGLONG pts{};
            hr(reader->ReadSample(index_,0,&index,&flags,&pts,pending_.GetAddressOf()));
            lastReaderFlags_=static_cast<std::uint32_t>(flags);
            stage_=R7_DECODER_READ_FLAGS;
            need((flags&(MF_SOURCE_READERF_ERROR|MF_SOURCE_READERF_NATIVEMEDIATYPECHANGED|
                         MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED|MF_SOURCE_READERF_STREAMTICK|
                         MF_SOURCE_READERF_NEWSTREAM))==0);
            sourceEof_=(flags&MF_SOURCE_READERF_ENDOFSTREAM)!=0;
            need(index==index_);
            if(pending_){
                stage_=R7_DECODER_SAMPLE;
                DWORD length{};hr(pending_->GetTotalLength(&length));need(length>0&&length<=(audio_?65536u:8u*1024u*1024u));
                if(!audio_){
                    LONGLONG samplePts{};hr(pending_->GetSampleTime(&samplePts));
                    lastVideoInputPts_=samplePts;
                    need(samplePts>=0&&samplePts<=f_.duration100ns+2*kTicks&&pts>=0&&pts<=f_.duration100ns+2*kTicks&&
                         discrepancy(pts,samplePts)<=2,kTimeline);
                    if(minVideoInputPts_<0||samplePts<minVideoInputPts_){
                        need(outputs_==0,kTimeline);minVideoInputPts_=samplePts;
                    }
                }
                stalled_=0;
            }
        }
        if(pending_){
            stage_=R7_DECODER_INPUT;
            // A short output declaration is later admissible only when it
            // matches actual compressed input duration. Cache this metadata
            // only after the very same input was accepted, not on ReadSample.
            LONGLONG duration=-1;
            if(audio_){
                LONGLONG actual{};
                if(pending_->GetSampleDuration(&actual)==S_OK)duration=actual;
            }
            const auto status=mft_->ProcessInput(0,pending_.Get(),0);
            if(status==MF_E_NOTACCEPTING){need(++stalled_<=16);return false;}
            hr(status);
            if(audio_){
                lastAcceptedAudioDuration_=status==S_OK?duration:-1;
                if(status==S_OK)++verifiedAudioInputs_;
            }
            ++acceptedInputs_;pending_.Reset();stalled_=0;return false;
        }
        if(sourceEof_){
            stage_=R7_DECODER_NOTIFY_END;
            hr(mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM,0));
            stage_=R7_DECODER_DRAIN;
            hr(mft_->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN,0));draining_=true;return false;
        }
        need(++stalled_<=16);return false;
    }
    HRESULT close() noexcept{
        HRESULT first=S_OK;pending_.Reset();
        if(mft_){
            const auto a=mft_->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH,0);
            const auto b=mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING,0);
            if(FAILED(a))first=a;else if(FAILED(b))first=b;
            mft_.Reset();
        }
        input_.Reset();return first;
    }
};
struct DeviceClock {bool valid=false;std::uint64_t position=0,frequency=0;std::int64_t ticks=-1;};
class LocalAudio {
    ComPtr<IAudioClient> client_;
    ComPtr<IAudioRenderClient> render_;
    ComPtr<IAudioClock> clock_;
    ComPtr<ISimpleAudioVolume> volume_;
    UINT32 capacity_=0,rate_=0,align_=0;
    UINT64 frequency_=0;
    UINT32 lastPadding_=UINT32_MAX;
    DeviceClock measured_{};
    bool initialized_=false,running_=false,started_=false,muted_=true;
public:
    void init(const R7Facts& f){
        (void)fixedModule(L"audioses.dll");
        auto enumerator=fixedClass<IMMDeviceEnumerator>(L"MMDevAPI.dll",kEndpointEnumerator);
        ComPtr<IMMDevice> endpoint;hr(enumerator->GetDefaultAudioEndpoint(eRender,eMultimedia,endpoint.GetAddressOf()));
        ComPtr<IMMEndpoint> flow;hr(endpoint.As(&flow));EDataFlow direction{};
        hr(flow->GetDataFlow(&direction));need(direction==eRender);
        hr(endpoint->Activate(__uuidof(IAudioClient),CLSCTX_INPROC_SERVER,nullptr,
                              reinterpret_cast<void**>(client_.GetAddressOf())));
        WAVEFORMATEX pcm{};
        pcm.wFormatTag=WAVE_FORMAT_PCM;pcm.nChannels=static_cast<WORD>(f.channels);pcm.nSamplesPerSec=f.rate;
        pcm.wBitsPerSample=16;pcm.nBlockAlign=static_cast<WORD>(f.channels*2);
        pcm.nAvgBytesPerSec=f.rate*pcm.nBlockAlign;
        GUID ownSession{};hr(CoCreateGuid(&ownSession));need(ownSession!=GUID_NULL);
        // Shared explicit PCM conversion is performed by the OS local audio
        // engine only. No capture, exclusive mode, endpoint/master settings,
        // cross-process session or persistent volume state.
        constexpr DWORD flags=AUDCLNT_STREAMFLAGS_NOPERSIST|AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM|
                              AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        hr(client_->Initialize(AUDCLNT_SHAREMODE_SHARED,flags,2000000,0,&pcm,&ownSession));
        initialized_=true;rate_=f.rate;align_=pcm.nBlockAlign;
        hr(client_->GetBufferSize(&capacity_));
        need(capacity_>0&&capacity_<=rate_&&validPcmQueue(rate_,capacity_));
        hr(client_->GetService(IID_PPV_ARGS(render_.GetAddressOf())));
        hr(client_->GetService(IID_PPV_ARGS(clock_.GetAddressOf())));
        hr(client_->GetService(IID_PPV_ARGS(volume_.GetAddressOf())));
        hr(clock_->GetFrequency(&frequency_));need(clockTicks(0,frequency_)==0);
        // Verify mute before *any* start or render data, and never persist it.
        setMuted(true);
    }
    bool started()const{return started_;}
    bool running()const{return running_;}
    bool muted()const{return muted_;}
    UINT32 capacity()const{return capacity_;}
    UINT32 lastPadding()const{return lastPadding_;}
    DeviceClock measured()const{return measured_;}
    void checkMute(){
        BOOL actual{};hr(volume_->GetMute(&actual));need((actual!=FALSE)==muted_,E_ACCESSDENIED);
    }
    void setMuted(bool mute){
        need(volume_.Get()!=nullptr);hr(volume_->SetMute(mute?TRUE:FALSE,nullptr));
        muted_=mute;checkMute();
    }
    UINT32 padding(){
        lastPadding_=UINT32_MAX;
        UINT32 p{};hr(client_->GetCurrentPadding(&p));lastPadding_=p;need(p<=capacity_);return p;
    }
    UINT32 submit(const std::uint8_t* data,UINT32 frames){
        need(data&&frames>0&&validPcmQueue(rate_,frames));checkMute();
        const auto n=std::min<UINT32>(frames,capacity_-padding());
        if(!n)return 0;
        BYTE* dst{};hr(render_->GetBuffer(n,&dst));
        if(!dst){(void)render_->ReleaseBuffer(0,0);throw Failure{E_FAIL};}
        std::memcpy(dst,data,static_cast<std::size_t>(n)*align_);
        hr(render_->ReleaseBuffer(n,0)); // only actual original PCM, never synthetic padding
        return n;
    }
    void start(){
        need(!running_&&padding()>0,kTimeline);checkMute();
        if(!started_){
            UINT64 offset{};hr(clock_->GetPosition(&offset,nullptr));need(offset==0,kTimeline);
        }
        hr(client_->Start());running_=true;started_=true;
    }
    void stop(){
        if(running_){hr(client_->Stop());running_=false;}
    }
    DeviceClock measure(){
        measured_={};
        if(!started_)return {};
        UINT64 frequency{},position{};
        hr(clock_->GetFrequency(&frequency));measured_.frequency=frequency;need(frequency==frequency_,kTimeline);
        const auto status=clock_->GetPosition(&position,nullptr);hr(status);
        measured_.position=position;
        // S_FALSE is an imprecise measurement: do not advance video on it.
        if(status!=S_OK)return {};
        const auto ticks=clockTicks(position,frequency);measured_.ticks=ticks;need(ticks>=0,kTimeline);
        measured_.valid=true;
        return {true,position,frequency,ticks};
    }
    HRESULT close() noexcept{
        HRESULT first=S_OK;
        auto remember=[&](HRESULT h){if(FAILED(h)&&SUCCEEDED(first))first=h;};
        // Always attempt every own-session teardown, even if one call fails.
        if(volume_)remember(volume_->SetMute(TRUE,nullptr));
        if(client_&&initialized_){remember(client_->Stop());remember(client_->Reset());}
        running_=false;started_=false;muted_=true;initialized_=false;
        volume_.Reset();clock_.Reset();render_.Reset();client_.Reset();
        return first;
    }
};

class Session {
    R7Facts f_;
    DWORD owner_=GetCurrentThreadId();
    bool com_=false,mf_=false,closed_=false,faulted_=false,paused_=false,ended_=false;
    ComPtr<IStream> admitted_;
    ComPtr<IMFByteStream> stream_;
    ComPtr<IMFByteStreamHandler> openingHandler_;
    ComPtr<Callback> openingCallback_;
    ComPtr<IUnknown> openingCancel_;
    ComPtr<IMFMediaSource> source_;
    ComPtr<IMFSourceReader> reader_;
    Decoder audio_,video_;
    LocalAudio device_;
    std::deque<DecodedFrame> pictures_;
    PcmPacket pendingPcm_;
    UINT32 pendingAt_=0,pendingEnd_=0;
    bool havePcmOrigin_=false,trimmedPcmTail_=false,discardedAacDrainSuffix_=false;
    UINT32 videoRateNum_=0,videoRateDen_=0,expectedVideoFrames_=0,decodedVideoFrames_=0;
    std::int64_t rawVideoOrigin_=-1;
    std::int64_t pcmFirst_=0,mediaAudioOrigin_=0,lastVideo_=-1,clockMedia_=-1;
    std::uint64_t decodedPcm_=0,skipPcm_=0,maxPcm_=0,submitted_=0;
    DeviceClock lastClock_{};
    unsigned noClockTicks_=0;
    std::int64_t pausedPosition_=-1;
    std::uint64_t idleSince_=0;
    std::uint32_t stage_=0,returnedVideoFrames_=0;
    FailureSnapshotStore failure_;
    HRESULT faultCleanup_=S_OK;
    void openSource(){
        openingHandler_=fixedClass<IMFByteStreamHandler>(L"mfmp4srcsnk.dll",kMp4Handler);
        openingCallback_.Attach(new Callback(openingHandler_.Get()));
        need(openingCallback_->event()!=nullptr,E_OUTOFMEMORY);
        hr(openingHandler_->BeginCreateObject(stream_.Get(),nullptr,MF_RESOLUTION_MEDIASOURCE,nullptr,
                openingCancel_.GetAddressOf(),openingCallback_.Get(),nullptr));
        if(WaitForSingleObject(openingCallback_->event(),10000)!=WAIT_OBJECT_0){
            if(openingCancel_)(void)openingHandler_->CancelObjectCreation(openingCancel_.Get());
            // Pending callback must not outlive its native module or immutable
            // COM lease. A non-terminating cancellation poisons this instance
            // permanently; caller retains no handle and no audio device exists.
            if(WaitForSingleObject(openingCallback_->event(),5000)!=WAIT_OBJECT_0)throw UnresolvedOpen{};
            throw Failure{HRESULT_FROM_WIN32(ERROR_TIMEOUT)};
        }
        hr(openingCallback_->status());
        need(openingCallback_->kind()==MF_OBJECT_MEDIASOURCE&&openingCallback_->value()!=nullptr);
        hr(openingCallback_->value()->QueryInterface(IID_PPV_ARGS(source_.GetAddressOf())));
        openingCancel_.Reset();openingCallback_.Reset();openingHandler_.Reset();
    }
    void bindTracks(){
        ComPtr<IMFPresentationDescriptor> desc;hr(source_->CreatePresentationDescriptor(desc.GetAddressOf()));
        DWORD tracks{};hr(desc->GetStreamDescriptorCount(&tracks));need(tracks==2);
        ComPtr<IMFAttributes> attrs;hr(MFCreateAttributes(attrs.GetAddressOf(),3));
        hr(attrs->SetUINT32(MF_READWRITE_DISABLE_CONVERTERS,TRUE));
        hr(attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS,FALSE));
        hr(attrs->SetUINT32(MF_SOURCE_READER_DISCONNECT_MEDIASOURCE_ON_SHUTDOWN,TRUE));
        hr(MFCreateSourceReaderFromMediaSource(source_.Get(),attrs.Get(),reader_.GetAddressOf()));
        DWORD ai=UINT32_MAX,vi=UINT32_MAX;ComPtr<IMFMediaType> at,vt;
        for(DWORD i=0;i<tracks;++i){
            BOOL selected{};ComPtr<IMFStreamDescriptor> sd;
            hr(desc->GetStreamDescriptorByIndex(i,&selected,sd.GetAddressOf()));
            ComPtr<IMFMediaTypeHandler> th;hr(sd->GetMediaTypeHandler(th.GetAddressOf()));
            GUID major{};hr(th->GetMajorType(&major));ComPtr<IMFMediaType> native;
            hr(reader_->GetNativeMediaType(i,0,native.GetAddressOf()));
            if(major==MFMediaType_Audio&&ai==UINT32_MAX){verifyNativeType(native.Get(),true,f_);ai=i;at=native;}
            else if(major==MFMediaType_Video&&vi==UINT32_MAX){verifyNativeType(native.Get(),false,f_);vi=i;vt=native;}
            else throw Failure{kUnsupported};
        }
        need(ai!=UINT32_MAX&&vi!=UINT32_MAX);
        hr(reader_->SetStreamSelection(kAllStreams,FALSE));
        hr(reader_->SetStreamSelection(ai,TRUE));hr(reader_->SetStreamSelection(vi,TRUE));
        hr(reader_->SetCurrentMediaType(ai,nullptr,at.Get()));hr(reader_->SetCurrentMediaType(vi,nullptr,vt.Get()));
        ComPtr<IMFMediaType> actualA,actualV;
        hr(reader_->GetCurrentMediaType(ai,actualA.GetAddressOf()));hr(reader_->GetCurrentMediaType(vi,actualV.GetAddressOf()));
        verifyNativeType(actualA.Get(),true,f_);verifyNativeType(actualV.Get(),false,f_);
        hr(MFGetAttributeRatio(actualV.Get(),MF_MT_FRAME_RATE,&videoRateNum_,&videoRateDen_));
        expectedVideoFrames_=expectedCfrFrames(f_.duration100ns,videoRateNum_,videoRateDen_);
        need(expectedVideoFrames_>0,kTimeline);
        audio_.init(actualA.Get(),ai,true,f_);video_.init(actualV.Get(),vi,false,f_);
    }
    bool hasPendingPcm()const{return pendingAt_<pendingEnd_;}
    void recordPcm(PcmPacket&& packet){
        stage_=R7_FAILURE_PCM_SHAPE;
        need(!hasPendingPcm()&&!trimmedPcmTail_&&packet.count>0&&validPcmQueue(f_.rate,packet.count),kTimeline);
        const auto tolerance=(kTicks+f_.rate-1)/f_.rate;
        if(!havePcmOrigin_){
            pcmFirst_=packet.pts;need(pcmFirst_>=-2*kTicks&&pcmFirst_<=tolerance,kTimeline);
            skipPcm_=pcmFirst_<0?static_cast<std::uint64_t>((-pcmFirst_*f_.rate+kTicks-1)/kTicks):0;
            mediaAudioOrigin_=pcmFirst_+samplesToTicks(skipPcm_,f_.rate);
            need(mediaAudioOrigin_>=0&&mediaAudioOrigin_<=tolerance&&mediaAudioOrigin_<f_.duration100ns,kTimeline);
            maxPcm_=static_cast<std::uint64_t>((f_.duration100ns-mediaAudioOrigin_)*f_.rate/kTicks);
            need(maxPcm_>0,kTimeline);havePcmOrigin_=true;
        }
        stage_=R7_FAILURE_PCM_CONTINUITY;
        const auto expected=pcmFirst_+samplesToTicks(decodedPcm_,f_.rate);
        need(discrepancy(packet.pts,expected)<=tolerance,kTimeline);
        stage_=R7_FAILURE_PCM_BOUND;
        const auto prior=decodedPcm_;decodedPcm_+=packet.count;
        need(decodedPcm_<=static_cast<std::uint64_t>(f_.rate)*604u,kTimeline);
        // Keep only decoded samples within the admitted presentation edit.
        // Never fill a leading gap, reconstruct missing data or pad a tail.
        const auto first=std::max(prior,skipPcm_);
        const auto last=std::min(decodedPcm_,skipPcm_+maxPcm_);
        const auto kept=last>first?static_cast<std::uint32_t>(last-first):0u;
        const bool trimmedEdge=kept>0&&(first>prior||last<decodedPcm_)&&(first==skipPcm_||last==skipPcm_+maxPcm_);
        stage_=R7_FAILURE_PCM_DURATION;
        need(pcmDeclaredDurationOk(packet.declaredDuration,packet.count,kept,trimmedEdge,f_.rate),kTimeline);
        stage_=R7_FAILURE_PCM_RETAINED_EDGE;
        if(last<decodedPcm_&&kept>0&&last==skipPcm_+maxPcm_)trimmedPcmTail_=true;
        if(last<=first)return;
        pendingAt_=static_cast<UINT32>(first-prior);pendingEnd_=static_cast<UINT32>(last-prior);
        need(pendingEnd_<=packet.count&&pendingAt_<pendingEnd_,kTimeline);
        pendingPcm_=std::move(packet);
    }
    AacDrainSuffixContext drainSuffixContext()const{
        AacDrainSuffixContext c{};
        c.rate=f_.rate;c.duration=f_.duration100ns;c.pcmFirst=pcmFirst_;c.mediaOrigin=mediaAudioOrigin_;
        c.decoded=decodedPcm_;c.skipped=skipPcm_;c.maximum=maxPcm_;c.submitted=submitted_;
        c.pending=hasPendingPcm()?pendingEnd_-pendingAt_:0;
        c.inputs=audio_.verifiedAudioInputs();c.outputs=audio_.outputs();
        c.originKnown=havePcmOrigin_;c.trimmedTail=trimmedPcmTail_;
        c.sourceEof=audio_.sourceEof();c.draining=audio_.draining();c.alreadyDiscarded=discardedAacDrainSuffix_;
        return c;
    }
    void discardAacDrainSuffix(const AacDrainSuffixContext& c,const PcmPacket& packet){
        stage_=R7_FAILURE_PCM_DURATION;
        need(aacDrainSuffixPacketAllowed(c,packet.pts,packet.count,packet.declaredDuration,
            audio_.lastAcceptedAudioDuration()),kTimeline);
        stage_=R7_FAILURE_PCM_RETAINED_EDGE;
        need(!discardedAacDrainSuffix_&&!hasPendingPcm()&&trimmedPcmTail_&&havePcmOrigin_&&
            audio_.sourceEof()&&audio_.draining()&&audio_.acceptedInputs()==c.inputs&&
            audio_.verifiedAudioInputs()==c.inputs&&
            audio_.outputs()==c.outputs+1u&&decodedPcm_==c.decoded&&submitted_==c.submitted&&
            submitted_==maxPcm_&&packet.pcm.size()==static_cast<std::size_t>(packet.count)*f_.channels*2,
            kTimeline);
        // Count the actual decoder output, but never queue, submit, rescale or
        // otherwise consume its out-of-edit PCM. Retained PCM and device
        // clock remain untouched. The transform must still be truly drained.
        decodedPcm_+=packet.count;
        need(decodedPcm_<=static_cast<std::uint64_t>(f_.rate)*604u,kTimeline);
        discardedAacDrainSuffix_=true;
    }
    void pumpAudio(){
        for(unsigned step=0;step<16;++step){
            if(hasPendingPcm()){
                stage_=R7_FAILURE_PCM_SUBMIT;
                const auto offset=static_cast<std::size_t>(pendingAt_)*f_.channels*2;
                const auto n=device_.submit(pendingPcm_.pcm.data()+offset,pendingEnd_-pendingAt_);
                pendingAt_+=n;submitted_+=n;need(submitted_<=maxPcm_,kTimeline);
                if(!hasPendingPcm()){pendingPcm_={};pendingAt_=pendingEnd_=0;}
                if(!n||device_.padding()==device_.capacity())return;
            }else{
                stage_=R7_FAILURE_PCM_SUBMIT;
                if(audio_.done()||device_.padding()==device_.capacity())return;
                stage_=R7_FAILURE_AUDIO_DECODE;
                DecodedFrame unused;PcmPacket packet;
                const auto suffix=drainSuffixContext();
                if(audio_.step(reader_.Get(),unused,packet,&suffix)){
                    if(packet.pts>f_.duration100ns)discardAacDrainSuffix(suffix,packet);
                    else recordPcm(std::move(packet));
                }
            }
        }
    }
    void pumpVideo(){
        for(unsigned step=0;step<16&&pictures_.size()<kMaxBufferedVideoFrames&&!video_.done();++step){
            stage_=R7_FAILURE_VIDEO_DECODE;
            DecodedFrame frame;PcmPacket unused;
            if(video_.step(reader_.Get(),frame,unused)){
                stage_=R7_FAILURE_VIDEO_SHAPE;
                need(decodedVideoFrames_<expectedVideoFrames_&&frame.pts>=0&&
                     frame.pixels.size()==frameBytes(f_.width,f_.height),kTimeline);
                stage_=R7_FAILURE_VIDEO_ORIGIN;
                if(decodedVideoFrames_==0){
                    // Structural admission proved a single complete rate-1 edit.
                    // Anchor to the earliest actual *compressed* input seen
                    // during decoder priming, not blindly to its first output.
                    rawVideoOrigin_=video_.minVideoInputPts();
                    need(rawVideoOrigin_>=0&&rawVideoOrigin_<=2*kTicks&&frame.pts==rawVideoOrigin_,kTimeline);
                }
                need(rawVideoOrigin_==video_.minVideoInputPts()&&frame.pts>=rawVideoOrigin_,kTimeline);
                frame.pts-=rawVideoOrigin_; // measured relative presentation PTS, not an invented frame/timestamp
                stage_=R7_FAILURE_VIDEO_CADENCE;
                const auto expected=cfrFrameTicks(decodedVideoFrames_,videoRateNum_,videoRateDen_);
                need(expected>=0&&discrepancy(frame.pts,expected)<=2&&frame.pts>lastVideo_,kTimeline);
                ++decodedVideoFrames_;lastVideo_=frame.pts;pictures_.push_back(std::move(frame));
            }
        }
        if(video_.done()){
            stage_=R7_FAILURE_VIDEO_DRAIN_COVERAGE;
            const auto lastExpected=cfrFrameTicks(expectedVideoFrames_-1,videoRateNum_,videoRateDen_);
            need(decodedVideoFrames_==expectedVideoFrames_&&video_.acceptedInputs()==expectedVideoFrames_&&
                 lastExpected>=0&&discrepancy(lastVideo_,lastExpected)<=2,kTimeline);
        }
    }
    DeviceClock updateClock(){
        stage_=R7_FAILURE_CLOCK_SAMPLE;
        auto now=device_.measure();
        if(!now.valid){
            if(device_.started()&&!ended_&&!paused_)need(++noClockTicks_<=200,kTimeline);
            return {};
        }
        noClockTicks_=0;
        stage_=R7_FAILURE_CLOCK_MONOTONIC;
        need(havePcmOrigin_&&now.position>=lastClock_.position,kTimeline);
        if(lastClock_.valid)need(now.frequency==lastClock_.frequency,kTimeline);
        stage_=R7_FAILURE_PAUSED_CLOCK;
        if(paused_){if(pausedPosition_<0)pausedPosition_=now.ticks;else need(now.ticks==pausedPosition_,kTimeline);}
        stage_=R7_FAILURE_CLOCK_BEYOND_SUBMITTED;
        const auto actualEnd=mediaAudioOrigin_+samplesToTicks(submitted_,f_.rate);
        const auto time=mediaAudioOrigin_+now.ticks;
        const auto tolerance=(kTicks+f_.rate-1)/f_.rate;
        const bool audioComplete=audio_.done()&&!hasPendingPcm()&&device_.padding()==0;
        need(time<=actualEnd+tolerance||audioComplete,kTimeline);
        clockMedia_=std::min(time,actualEnd);lastClock_=now;
        return now;
    }
    void fillClock(R7TickResult& out,const DeviceClock& time){
        out.audioSubmittedFrames=submitted_;out.duration100ns=f_.duration100ns;
        if(time.valid){out.flags|=R7_AUDIO_CLOCK_VALID;out.deviceClockPosition=time.position;
            out.deviceClockFrequency=time.frequency;out.clockPts100ns=clockMedia_;}
        if(paused_)out.flags|=R7_PAUSED;
        if(device_.muted())out.flags|=R7_MUTED;
        if(ended_)out.flags|=R7_ENDED;
    }
public:
    explicit Session(const R7Facts& facts):f_(facts){}
    DWORD owner()const{return owner_;}
    void open(IStream* admitted){
        hr(CoInitializeEx(nullptr,COINIT_MULTITHREADED));com_=true;
        pinOwnModule();
        // Verify every explicit code entry and loaded component before media
        // operations. Only System32 relative names internal to this DLL.
        for(const wchar_t* name:{L"wintrust.dll",L"crypt32.dll",L"ole32.dll",L"mfplat.dll",L"mf.dll",
             L"mfreadwrite.dll",L"mfmp4srcsnk.dll",L"msmpeg2vdec.dll",L"MSAudDecMFT.dll"})
            (void)fixedModule(name);
        admitted_=admitted;STATSTG stat{};hr(admitted_->Stat(&stat,STATFLAG_NONAME));
        const bool unnamed=stat.pwcsName==nullptr;if(stat.pwcsName)CoTaskMemFree(stat.pwcsName);
        need(unnamed&&stat.type==STGTY_STREAM&&stat.cbSize.QuadPart==f_.bytes&&(stat.grfMode&3u)==STGM_READ);
        LARGE_INTEGER zero{};hr(admitted_->Seek(zero,STREAM_SEEK_SET,nullptr));
        hr(MFStartup(MF_VERSION,MFSTARTUP_LITE));mf_=true;
        hr(MFCreateMFByteStreamOnStream(admitted_.Get(),stream_.GetAddressOf()));
        DWORD caps{};QWORD length{};hr(stream_->GetCapabilities(&caps));hr(stream_->GetLength(&length));
        need((caps&MFBYTESTREAM_IS_READABLE)&&(caps&MFBYTESTREAM_IS_SEEKABLE)&&
             !(caps&MFBYTESTREAM_IS_REMOTE)&&!(caps&MFBYTESTREAM_IS_WRITABLE)&&length==f_.bytes);
        openSource();bindTracks();device_.init(f_);idleSince_=GetTickCount64();
    }
    void tick(std::uint8_t* bgra,std::uint32_t capacity,R7TickResult& result){
        stage_=R7_FAILURE_TICK_BOUNDARY;
        need(!faulted_&&!closed_,E_ABORT);need(bgra&&capacity==frameBytes(f_.width,f_.height),E_INVALIDARG);
        stage_=R7_FAILURE_MUTE_VERIFY;
        device_.checkMute();
        if(ended_||paused_){fillClock(result,updateClock());return;}
        stage_=R7_FAILURE_UNDERRUN;
        if(device_.running()&&device_.padding()==0&&(!audio_.done()||hasPendingPcm()))throw Failure{kTimeline};
        pumpAudio();pumpVideo();
        stage_=R7_FAILURE_START;
        if(!device_.started()){
            const auto minimum=std::min<UINT32>(device_.capacity(),f_.rate/10);
            if(!pictures_.empty()&&submitted_>0&&(device_.padding()>=minimum||audio_.done())){
                device_.start();idleSince_=GetTickCount64();
            }else need(GetTickCount64()-idleSince_<=10000,kTimeline);
        }
        const auto time=updateClock();
        stage_=R7_FAILURE_AUDIO_COVERAGE;
        if(audio_.done()&&!hasPendingPcm())need(havePcmOrigin_&&submitted_==maxPcm_,kTimeline);
        stage_=R7_FAILURE_VIDEO_STARVATION;
        if(time.valid&&pictures_.empty()&&!video_.done()&&lastVideo_>=0)need(clockMedia_-lastVideo_<=2*kTicks,kTimeline);
        if(time.valid&&!pictures_.empty()&&dueFrame(pictures_.front().pts,clockMedia_)){
            // If UI was delayed, render the newest actual due frame. Never
            // synthesize intermediate frames or paint a future timestamp.
            if(pictures_.size()==2&&dueFrame(pictures_[1].pts,clockMedia_))pictures_.pop_front();
            auto& frame=pictures_.front();
            stage_=R7_FAILURE_FRAME_LATENESS;
            need(clockMedia_-frame.pts<=2*kTicks,kTimeline);
            std::memcpy(bgra,frame.pixels.data(),frame.pixels.size());
            result.flags|=R7_FRAME_READY;result.width=f_.width;result.height=f_.height;result.stride=f_.width*4;
            result.bytesWritten=static_cast<std::uint32_t>(frame.pixels.size());result.framePts100ns=frame.pts;
            pictures_.pop_front();
        }
        stage_=R7_FAILURE_TERMINAL_BOUNDS;
        if(time.valid&&audio_.done()&&!hasPendingPcm()&&device_.padding()==0){
            const auto final=mediaAudioOrigin_+samplesToTicks(submitted_,f_.rate);
            // Stream-relative actual clock must complete submitted PCM.
            if(clockMedia_+(kTicks+f_.rate-1)/f_.rate>=final){
                stage_=R7_FAILURE_TERMINAL_STOP;
                device_.stop();
                stage_=R7_FAILURE_TERMINAL_BOUNDS;
                need(lastVideo_>=0&&submitted_>0,kTimeline);
                if(!pictures_.empty())need(pictures_.back().pts<=final,kTimeline);
                if(video_.done()&&pictures_.empty()){
                    stage_=R7_FAILURE_TERMINAL_COVERAGE;
                    const auto lastExpected=cfrFrameTicks(expectedVideoFrames_-1,videoRateNum_,videoRateDen_);
                    need(decodedVideoFrames_==expectedVideoFrames_&&video_.acceptedInputs()==expectedVideoFrames_&&
                         lastExpected>=0&&discrepancy(lastVideo_,lastExpected)<=2&&lastVideo_<=final&&
                         submitted_==maxPcm_&&final>=f_.duration100ns-(kTicks+f_.rate-1)/f_.rate,kTimeline);
                    ended_=true;
                }
            }
        }
        fillClock(result,time);
    }
    void setPause(bool pause){
        stage_=pause?R7_FAILURE_PAUSE:R7_FAILURE_RESUME;
        need(!faulted_&&!closed_&&!ended_,E_ABORT);if(paused_==pause)return;
        if(pause){
            device_.stop();const auto c=device_.measure();pausedPosition_=c.valid?c.ticks:-1;
            paused_=true;
        }else{
            paused_=false;pausedPosition_=-1;idleSince_=GetTickCount64();
            if(device_.started()){if(device_.padding()>0)device_.start();else need(audio_.done()&&!hasPendingPcm(),kTimeline);}
        }
    }
    void setMute(bool mute){
        stage_=R7_FAILURE_SET_MUTE;
        need(!faulted_&&!closed_&&!ended_,E_ABORT);device_.setMuted(mute);
    }
    void noteReturnedFrame(const R7TickResult& result) noexcept{
        if(result.flags&R7_FRAME_READY)++returnedVideoFrames_;
    }
    HRESULT failureSnapshot(R7FailureSnapshot* result) const noexcept{
        return failure_.copyTo(result);
    }
    void fail(HRESULT status) noexcept{
        // Capture only cached numeric observations before original teardown.
        // No probing, logging, allocation or untrusted strings in this path.
        auto d=emptyFailureSnapshot();
        d.stage=stage_;
        d.flags=(audio_.sourceEof()?R7_DIAG_AUDIO_EOF:0u)|
            (audio_.draining()?R7_DIAG_AUDIO_DRAINING:0u)|(audio_.done()?R7_DIAG_AUDIO_DONE:0u)|
            (video_.sourceEof()?R7_DIAG_VIDEO_EOF:0u)|(video_.draining()?R7_DIAG_VIDEO_DRAINING:0u)|
            (video_.done()?R7_DIAG_VIDEO_DONE:0u)|(havePcmOrigin_?R7_DIAG_PCM_ORIGIN:0u)|
            (trimmedPcmTail_?R7_DIAG_PCM_TAIL_TRIMMED:0u)|
            (device_.started()?R7_DIAG_DEVICE_STARTED:0u)|(device_.running()?R7_DIAG_DEVICE_RUNNING:0u)|
            (device_.muted()?R7_DIAG_MUTED:0u)|(paused_?R7_DIAG_PAUSED:0u)|(ended_?R7_DIAG_ENDED:0u);
        d.audioStage=audio_.stage();d.videoStage=video_.stage();
        d.lastAudioReaderFlags=audio_.lastReaderFlags();d.lastVideoReaderFlags=video_.lastReaderFlags();
        d.audioReads=audio_.reads();d.audioInputs=audio_.acceptedInputs();d.audioOutputs=audio_.outputs();
        d.videoReads=video_.reads();d.videoInputs=video_.acceptedInputs();d.videoOutputs=video_.outputs();
        d.expectedVideoFrames=expectedVideoFrames_;d.decodedVideoFrames=decodedVideoFrames_;
        d.returnedVideoFrames=returnedVideoFrames_;
        d.pendingPcmFrames=pendingEnd_>=pendingAt_?pendingEnd_-pendingAt_:0;
        d.queuedVideoFrames=static_cast<std::uint32_t>(pictures_.size());
        d.paddingFrames=device_.lastPadding();d.deviceCapacity=device_.capacity();
        if(d.paddingFrames!=UINT32_MAX)d.flags|=R7_DIAG_PADDING_KNOWN;
        d.lastPcmCount=audio_.lastAudioOutputCount();d.noClockTicks=noClockTicks_;
        d.pcmFirstPts=havePcmOrigin_?pcmFirst_:-1;
        d.lastPcmPts=audio_.lastAudioOutputPts();d.lastPcmDuration=audio_.lastAudioOutputDuration();
        d.mediaAudioOrigin=havePcmOrigin_?mediaAudioOrigin_:-1;d.rawVideoOrigin=rawVideoOrigin_;
        d.lastVideoPts=lastVideo_;d.lastCompressedVideoPts=video_.lastVideoInputPts();
        d.clockPts=clockMedia_;d.duration=f_.duration100ns;
        const auto measured=device_.measured();
        d.devicePosition=measured.position;d.deviceFrequency=measured.frequency;d.rawClockTicks=measured.ticks;
        if(measured.valid)d.flags|=R7_DIAG_RAW_CLOCK_VALID;
        d.decodedPcm=decodedPcm_;d.skippedPcm=skipPcm_;d.maxPcm=maxPcm_;d.submittedPcm=submitted_;
        failure_.remember(d,status);
        faulted_=true;
        const auto cleanup=device_.close();
        if(FAILED(cleanup)&&SUCCEEDED(faultCleanup_))faultCleanup_=cleanup;
        pictures_.clear();pendingPcm_={};pendingAt_=pendingEnd_=0;
    }
    HRESULT close() noexcept{
        if(closed_)return S_OK;
        // Any failure-time device cleanup already ran once. Preserve its
        // actual HRESULT as part of Close, without replacing playback failure.
        closed_=true;HRESULT first=faultCleanup_;
        auto remember=[&](HRESULT h){if(FAILED(h)&&SUCCEEDED(first))first=h;};
        remember(device_.close());pictures_.clear();pendingPcm_={};pendingAt_=pendingEnd_=0;
        remember(audio_.close());remember(video_.close());reader_.Reset();
        if(source_){remember(source_->Shutdown());source_.Reset();}
        else if(openingCallback_&&openingCallback_->value()&&openingCallback_->kind()==MF_OBJECT_MEDIASOURCE){
            ComPtr<IMFMediaSource> recovered;
            if(SUCCEEDED(openingCallback_->value()->QueryInterface(IID_PPV_ARGS(recovered.GetAddressOf()))))
                remember(recovered->Shutdown());
        }
        openingCancel_.Reset();openingCallback_.Reset();openingHandler_.Reset();
        if(stream_){remember(stream_->Close());stream_.Reset();}
        admitted_.Reset();
        if(mf_){remember(MFShutdown());mf_=false;}
        if(com_){CoUninitialize();com_=false;}
        return first;
    }
    ~Session(){(void)close();}
};
// Opaque monotonic token, not a heap address: stale tokens cannot alias a
// subsequent allocation. Exactly one lease, all public calls serialized;
// wrong thread/generation is rejected before dereferencing the session.
std::mutex gate;
Session* active=nullptr; // owner calls Close; no COM teardown under loader lock at process exit
Session* quarantined=nullptr; // only unresolved async pre-device open; process lifetime
std::uintptr_t currentToken=0,nextToken=1;
HRESULT checkedSession(void* token,Session*& out){
    out=nullptr;
    if(!token||!active||reinterpret_cast<std::uintptr_t>(token)!=currentToken)return E_INVALIDARG;
    if(active->owner()!=GetCurrentThreadId())return RPC_E_WRONG_THREAD;
    out=active;return S_OK;
}
HRESULT genericFailure() noexcept{
    try{throw;}
    catch(const Failure& e){return FAILED(e.code)?e.code:E_FAIL;}
    catch(const std::bad_alloc&){return E_OUTOFMEMORY;}
    catch(...){return E_FAIL;}
}
void initTickResult(R7TickResult& result){
    result={};result.size=static_cast<std::uint32_t>(sizeof(result));result.version=R7_ABI_VERSION;
    result.framePts100ns=-1;result.clockPts100ns=-1;
}
} // namespace

extern "C" HRESULT __stdcall R7Open(IStream* admitted,const R7Facts* facts,void** session) noexcept{
    if(!session)return E_POINTER;*session=nullptr;
    if(!admitted||!facts||!validFacts(*facts))return E_INVALIDARG;
    try{
        const std::lock_guard<std::mutex> lock(gate);
        if(active||quarantined||nextToken==0||nextToken==UINTPTR_MAX)return E_ACCESSDENIED;
        auto candidate=std::make_unique<Session>(*facts);
        try{candidate->open(admitted);}
        catch(const UnresolvedOpen&){
            quarantined=candidate.release(); // never free under an unresolved callback
            return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        }catch(...){return genericFailure();}
        currentToken=nextToken++;
        active=candidate.release();
        *session=reinterpret_cast<void*>(currentToken);
        return S_OK;
    }catch(...){return genericFailure();}
}
extern "C" HRESULT __stdcall R7Tick(void* token,std::uint8_t* bgra,std::uint32_t capacity,R7TickResult* result) noexcept{
    if(!result||result->size!=sizeof(R7TickResult)||result->version!=R7_ABI_VERSION)return E_INVALIDARG;
    initTickResult(*result);
    try{
        const std::lock_guard<std::mutex> lock(gate);
        Session* s=nullptr;const auto check=checkedSession(token,s);if(FAILED(check))return check;
        try{s->tick(bgra,capacity,*result);s->noteReturnedFrame(*result);return S_OK;}
        catch(...){const auto rc=genericFailure();s->fail(rc);initTickResult(*result);result->status=static_cast<std::uint32_t>(rc);return rc;}
    }catch(...){return genericFailure();}
}
extern "C" HRESULT __stdcall R7SetPaused(void* token,int paused) noexcept{
    if(paused!=0&&paused!=1)return E_INVALIDARG;
    try{
        const std::lock_guard<std::mutex> lock(gate);
        Session* s=nullptr;const auto check=checkedSession(token,s);if(FAILED(check))return check;
        try{s->setPause(paused!=0);return S_OK;}catch(...){const auto rc=genericFailure();s->fail(rc);return rc;}
    }catch(...){return genericFailure();}
}
extern "C" HRESULT __stdcall R7SetMuted(void* token,int muted) noexcept{
    if(muted!=0&&muted!=1)return E_INVALIDARG;
    try{
        const std::lock_guard<std::mutex> lock(gate);
        Session* s=nullptr;const auto check=checkedSession(token,s);if(FAILED(check))return check;
        try{s->setMute(muted!=0);return S_OK;}catch(...){const auto rc=genericFailure();s->fail(rc);return rc;}
    }catch(...){return genericFailure();}
}
extern "C" HRESULT __stdcall R7GetFailureSnapshot(void* token,R7FailureSnapshot* result) noexcept{
    if(!validFailureDestination(result))return E_INVALIDARG;
    *result=emptyFailureSnapshot();
    try{
        const std::lock_guard<std::mutex> lock(gate);
        Session* s=nullptr;const auto check=checkedSession(token,s);if(FAILED(check))return check;
        return s->failureSnapshot(result);
    }catch(...){return genericFailure();}
}
extern "C" HRESULT __stdcall R7Close(void* token) noexcept{
    try{
        const std::lock_guard<std::mutex> lock(gate);
        Session* s=nullptr;const auto check=checkedSession(token,s);if(FAILED(check))return check;
        // Valid owner call retires regardless of teardown HRESULT.
        currentToken=0;active=nullptr;const auto rc=s->close();delete s;return rc;
    }catch(...){return genericFailure();}
}
