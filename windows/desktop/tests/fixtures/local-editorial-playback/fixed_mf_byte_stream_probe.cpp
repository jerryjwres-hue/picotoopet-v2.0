// Test-only native feasibility probe. Never a shipped application/helper.
// Only the exact public synthetic *silent* fixture is admitted by hosted CI.
#define NOMINMAX
#include <windows.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mftransform.h>
#include <wrl/client.h>
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <iterator>
#include <new>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <vector>

using Microsoft::WRL::ComPtr;
namespace {
constexpr GUID kMp4Handler{0x271c3902,0x6095,0x4c45,{0xa2,0x2f,0x20,0x09,0x18,0x16,0xee,0x9e}};
constexpr GUID kH264Decoder{0x62ce7e72,0x4c71,0x4d20,{0xb1,0x5d,0x45,0x28,0x31,0xa8,0x7d,0x9d}};
constexpr DWORD kFirstVideoStream=static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM);
constexpr size_t kFixtureBytes = 12996;  // 96x64, 10fps, one silent second.
using Bytes = std::vector<BYTE>;

void require(bool value, const char* stage) {
    if (!value) throw std::runtime_error(stage);
}
void hr(HRESULT value, const char* stage) {
    if (FAILED(value)) {
        std::cerr << stage << "; HRESULT=0x" << std::hex
                  << static_cast<std::uint32_t>(value) << std::dec << "\n";
        throw std::runtime_error(stage);
    }
}

class FixedSystemModule {
    HMODULE module_{};
public:
    explicit FixedSystemModule(const wchar_t* name) {
        // No registered third-party COM factories, PATH probing, input-controlled DLL names.
        wchar_t sys[32768]{}, actual[32768]{};
        UINT len = GetSystemDirectoryW(sys, static_cast<UINT>(std::size(sys)));
        require(len > 0 && len < std::size(sys), "SYSTEM_DIRECTORY_UNAVAILABLE");
        const auto path = std::filesystem::path(sys) / name;
        module_ = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        require(module_ != nullptr, "FIXED_SYSTEM_MODULE_UNAVAILABLE");
        DWORD n = GetModuleFileNameW(module_, actual, static_cast<DWORD>(std::size(actual)));
        require(n > 0 && n < std::size(actual) && _wcsicmp(actual, path.c_str()) == 0,
                "SYSTEM_MODULE_IDENTITY_MISMATCH");
    }
    // Test process lifetime only: keep the fixed module mapped through MFShutdown
    // and even an asynchronous-handler timeout. Never unload beneath a callback.
    ~FixedSystemModule() = default;
    FixedSystemModule(const FixedSystemModule&) = delete;
    FixedSystemModule& operator=(const FixedSystemModule&) = delete;
    template<typename T> ComPtr<T> create(REFCLSID clsid) {
        using GetFactory = HRESULT (STDAPICALLTYPE*)(REFCLSID, REFIID, void**);
#pragma warning(push)
#pragma warning(disable:4191)
        auto get = reinterpret_cast<GetFactory>(GetProcAddress(module_, "DllGetClassObject"));
#pragma warning(pop)
        require(get != nullptr, "FIXED_CLASS_FACTORY_UNAVAILABLE");
        ComPtr<IClassFactory> factory;
        hr(get(clsid, IID_PPV_ARGS(factory.GetAddressOf())), "FIXED_CLASS_FACTORY_FAILED");
        ComPtr<T> result;
        hr(factory->CreateInstance(nullptr, IID_PPV_ARGS(result.GetAddressOf())), "FIXED_COM_INSTANCE_FAILED");
        return result;
    }
};

// Implements *only* a read-only seekable stream over immutable already-admitted bytes.
// No file name, backing file, URL or shell object is visible to the media source.
class ReadOnlyMemory final : public IStream {
    std::atomic<ULONG> refs_{1};
    std::shared_ptr<const Bytes> bytes_;
    std::mutex gate_;
    std::size_t at_{};
public:
    ReadOnlyMemory(std::shared_ptr<const Bytes> bytes, std::size_t at=0)
        : bytes_(std::move(bytes)), at_(at) {}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != IID_ISequentialStream && iid != IID_IStream)
            return E_NOINTERFACE;
        *out = static_cast<IStream*>(this);
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG n = --refs_; if (!n) delete this; return n;
    }
    HRESULT STDMETHODCALLTYPE Read(void* dst, ULONG count, ULONG* got) override {
        if (got) *got = 0;
        if (!dst && count) return STG_E_INVALIDPOINTER;
        std::lock_guard lock(gate_);
        size_t n = std::min<size_t>(count, bytes_->size() - at_);
        if (n) std::memcpy(dst, bytes_->data() + at_, n);
        at_ += n;
        if (got) *got = static_cast<ULONG>(n);
        return n == count ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Write(const void*, ULONG, ULONG* n) override {
        if (n) *n = 0; return STG_E_ACCESSDENIED;
    }
    HRESULT STDMETHODCALLTYPE Seek(LARGE_INTEGER move, DWORD from, ULARGE_INTEGER* pos) override {
        std::lock_guard lock(gate_);
        const auto size = static_cast<std::int64_t>(bytes_->size());
        std::int64_t base = 0;
        if (from == STREAM_SEEK_CUR) base = static_cast<std::int64_t>(at_);
        else if (from == STREAM_SEEK_END) base = size;
        else if (from != STREAM_SEEK_SET) return STG_E_INVALIDFUNCTION;
        if (move.QuadPart < -base || move.QuadPart > size-base)
            return STG_E_INVALIDFUNCTION;
        at_ = static_cast<std::size_t>(base + move.QuadPart);
        if (pos) pos->QuadPart = at_;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetSize(ULARGE_INTEGER) override { return STG_E_ACCESSDENIED; }
    HRESULT STDMETHODCALLTYPE CopyTo(IStream*, ULARGE_INTEGER, ULARGE_INTEGER* read,
                                     ULARGE_INTEGER* written) override {
        if (read) read->QuadPart = 0;
        if (written) written->QuadPart = 0;
        return STG_E_INVALIDFUNCTION;
    }
    HRESULT STDMETHODCALLTYPE Commit(DWORD) override { return STG_E_ACCESSDENIED; }
    HRESULT STDMETHODCALLTYPE Revert() override { return STG_E_ACCESSDENIED; }
    HRESULT STDMETHODCALLTYPE LockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }
    HRESULT STDMETHODCALLTYPE UnlockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }
    HRESULT STDMETHODCALLTYPE Stat(STATSTG* result, DWORD) override {
        if (!result) return E_POINTER;
        std::memset(result, 0, sizeof(*result));
        result->type = STGTY_STREAM;
        result->cbSize.QuadPart = bytes_->size();
        result->grfMode = STGM_READ;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Clone(IStream** stream) override {
        if (!stream) return E_POINTER;
        *stream = nullptr;
        std::lock_guard lock(gate_);
        *stream = new (std::nothrow) ReadOnlyMemory(bytes_, at_);
        return *stream ? S_OK : E_OUTOFMEMORY;
    }
};

class Callback final : public IMFAsyncCallback {
    std::atomic<ULONG> refs_{1};
    HANDLE event_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    ComPtr<IMFByteStreamHandler> handler_;
    ComPtr<IUnknown> value_;
    MF_OBJECT_TYPE kind_ = MF_OBJECT_INVALID;
    HRESULT status_ = E_PENDING;
public:
    explicit Callback(IMFByteStreamHandler* handler) : handler_(handler) {}
    ~Callback() { if (event_) CloseHandle(event_); }
    HANDLE event() const { return event_; }
    HRESULT status() const { return status_; }
    MF_OBJECT_TYPE kind() const { return kind_; }
    IUnknown* value() const { return value_.Get(); }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != __uuidof(IMFAsyncCallback)) return E_NOINTERFACE;
        *out = static_cast<IMFAsyncCallback*>(this); AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG n = --refs_; if (!n) delete this; return n;
    }
    HRESULT STDMETHODCALLTYPE GetParameters(DWORD*, DWORD*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE Invoke(IMFAsyncResult* result) override {
        if (!result) return E_POINTER;
        status_ = handler_->EndCreateObject(result, &kind_, value_.GetAddressOf());
        return SetEvent(event_) ? S_OK : HRESULT_FROM_WIN32(GetLastError());
    }
};

struct MfLifetime {
    MfLifetime() { hr(MFStartup(MF_VERSION, MFSTARTUP_LITE), "MEDIA_FOUNDATION_LITE_STARTUP_FAILED"); }
    ~MfLifetime() { MFShutdown(); }
};
struct ComLifetime {
    ComLifetime() { hr(CoInitializeEx(nullptr, COINIT_MULTITHREADED), "COM_MTA_INIT_FAILED"); }
    ~ComLifetime() { CoUninitialize(); }
};

ComPtr<IMFMediaSource> openSource(IMFByteStreamHandler* handler, IMFByteStream* stream) {
    ComPtr<Callback> callback; callback.Attach(new Callback(handler));
    require(callback->event() != nullptr, "ASYNC_EVENT_UNAVAILABLE");
    ComPtr<IUnknown> cancel;
    hr(handler->BeginCreateObject(stream, nullptr, MF_RESOLUTION_MEDIASOURCE, nullptr,
                                  cancel.GetAddressOf(), callback.Get(), nullptr), "MP4_FIXED_HANDLER_BEGIN_FAILED");
    if (WaitForSingleObject(callback->event(), 10000) != WAIT_OBJECT_0) {
        if (cancel) handler->CancelObjectCreation(cancel.Get());
        // Bounded disposable CI test: never fall back to another parser or URL.
        throw std::runtime_error("MP4_FIXED_HANDLER_TIMEOUT");
    }
    hr(callback->status(), "MP4_FIXED_HANDLER_END_FAILED");
    require(callback->kind() == MF_OBJECT_MEDIASOURCE && callback->value()!=nullptr, "MP4_HANDLER_NOT_MEDIA_SOURCE");
    ComPtr<IMFMediaSource> source;
    hr(callback->value()->QueryInterface(IID_PPV_ARGS(source.GetAddressOf())), "MP4_MEDIA_SOURCE_INTERFACE_FAILED");
    return source;
}

void selectNv12(IMFTransform* decoder) {
    for (DWORD i=0; i<32; ++i) {
        ComPtr<IMFMediaType> output;
        auto status=decoder->GetOutputAvailableType(0,i,output.GetAddressOf());
        if (status==MF_E_NO_MORE_TYPES) break;
        hr(status,"H264_OUTPUT_TYPE_ENUM_FAILED");
        GUID subtype{};
        if (FAILED(output->GetGUID(MF_MT_SUBTYPE,&subtype)) || subtype!=MFVideoFormat_NV12) continue;
        UINT32 w{}, h{};
        if (FAILED(MFGetAttributeSize(output.Get(),MF_MT_FRAME_SIZE,&w,&h)) || w!=96 || h!=64) continue;
        hr(decoder->SetOutputType(0,output.Get(),0),"H264_NV12_OUTPUT_TYPE_FAILED");
        return;
    }
    throw std::runtime_error("H264_EXACT_NV12_OUTPUT_UNAVAILABLE");
}

struct Decoded { LONGLONG time{}; std::uint64_t digest{}; };
bool takeFrame(IMFTransform* decoder, Decoded& frame) {
    for (int change=0;change<3;++change) {
        MFT_OUTPUT_STREAM_INFO info{};
        hr(decoder->GetOutputStreamInfo(0,&info),"H264_OUTPUT_STREAM_INFO_FAILED");
        ComPtr<IMFSample> storage;
        if ((info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)==0) {
            hr(MFCreateSample(storage.GetAddressOf()),"H264_ALLOCATE_OUTPUT_SAMPLE_FAILED");
            ComPtr<IMFMediaBuffer> buffer;
            const DWORD size=std::max<DWORD>(info.cbSize,96*64*3/2);
            require(size<1024*1024,"H264_OUTPUT_BUFFER_OVERSIZE");
            if (info.cbAlignment)
                hr(MFCreateAlignedMemoryBuffer(size,info.cbAlignment-1,buffer.GetAddressOf()),"H264_ALLOCATE_ALIGNED_OUTPUT_FAILED");
            else
                hr(MFCreateMemoryBuffer(size,buffer.GetAddressOf()),"H264_ALLOCATE_OUTPUT_BUFFER_FAILED");
            hr(storage->AddBuffer(buffer.Get()),"H264_ATTACH_BUFFER_FAILED");
        }
        MFT_OUTPUT_DATA_BUFFER output{};
        output.dwStreamID=0;
        output.pSample=storage.Get();
        DWORD flags{};
        HRESULT status=decoder->ProcessOutput(0,1,&output,&flags);
        if (output.pEvents) output.pEvents->Release();
        ComPtr<IMFSample> provided;
        if (output.pSample && output.pSample!=storage.Get()) provided.Attach(output.pSample);
        if (status==MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
        if (status==MF_E_TRANSFORM_STREAM_CHANGE) { selectNv12(decoder); continue; }
        hr(status,"H264_PROCESS_OUTPUT_FAILED");
        auto sample=output.pSample;
        require(sample!=nullptr,"H264_DECODED_SAMPLE_MISSING");
        hr(sample->GetSampleTime(&frame.time),"H264_DECODED_TIME_MISSING");
        ComPtr<IMFMediaBuffer> pixels;
        hr(sample->ConvertToContiguousBuffer(pixels.GetAddressOf()),"H264_OUTPUT_CONTIGUOUS_FAILED");
        BYTE* bytes{}; DWORD capacity{}, length{};
        hr(pixels->Lock(&bytes,&capacity,&length),"H264_OUTPUT_LOCK_FAILED");
        if (!bytes || length < 96*64*3/2 || length > capacity) {
            pixels->Unlock(); throw std::runtime_error("H264_OUTPUT_PIXEL_BYTES_INVALID");
        }
        // Independent nonconstant pixel evidence, never expose decoded image bytes.
        BYTE low=255, high=0;
        frame.digest=1469598103934665603ULL;
        for (DWORD i=0;i<96*64;++i) {
            low=std::min(low,bytes[i]); high=std::max(high,bytes[i]);
            frame.digest=(frame.digest ^ bytes[i])*1099511628211ULL;
        }
        hr(pixels->Unlock(),"H264_OUTPUT_UNLOCK_FAILED");
        require(high-low>16,"H264_DECODED_LUMA_NOT_REAL_PATTERN");
        return true;
    }
    throw std::runtime_error("H264_OUTPUT_FORMAT_UNSTABLE");
}

void prove(const wchar_t* fixture) {
    const std::filesystem::path path(fixture);
    require(path.filename()==L"r6-synthetic-silent-h264.mp4","FIXTURE_NAME_INVALID");
    std::ifstream input(path,std::ios::binary|std::ios::ate);
    require(input && input.tellg()==static_cast<std::streamoff>(kFixtureBytes),"FIXTURE_LENGTH_MISMATCH");
    auto bytes=std::make_shared<Bytes>(kFixtureBytes);
    input.seekg(0);
    require(bool(input.read(reinterpret_cast<char*>(bytes->data()),static_cast<std::streamsize>(kFixtureBytes))),"FIXTURE_READ_FAILED");
    input.close();

    ComLifetime com; MfLifetime mf;
    FixedSystemModule mp4(L"mfmp4srcsnk.dll"), h264(L"msmpeg2vdec.dll");
    auto handler=mp4.create<IMFByteStreamHandler>(kMp4Handler);
    ComPtr<IStream> memory;
    memory.Attach(new ReadOnlyMemory(bytes));
    bytes.reset();  // Sole remaining storage owner is the immutable stream.
    ULONG changed=99; BYTE dummy{};
    require(memory->Write(&dummy,1,&changed)==STG_E_ACCESSDENIED && changed==0,"STREAM_WRITE_NOT_REJECTED");
    ComPtr<IMFByteStream> stream;
    hr(MFCreateMFByteStreamOnStream(memory.Get(),stream.GetAddressOf()),"MF_READONLY_STREAM_WRAPPER_FAILED");
    DWORD caps{};
    hr(stream->GetCapabilities(&caps),"MF_STREAM_CAPABILITIES_FAILED");
    require((caps&MFBYTESTREAM_IS_READABLE) && (caps&MFBYTESTREAM_IS_SEEKABLE) &&
            !(caps&MFBYTESTREAM_IS_REMOTE) && !(caps&MFBYTESTREAM_IS_WRITABLE),
            "MF_STREAM_NOT_LOCAL_READONLY");
    QWORD streamLength{};
    hr(stream->GetLength(&streamLength),"MF_STREAM_LENGTH_FAILED");
    require(streamLength==kFixtureBytes,"MF_STREAM_LENGTH_MISMATCH");
    auto source=openSource(handler.Get(),stream.Get());
    ComPtr<IMFPresentationDescriptor> descriptor;
    hr(source->CreatePresentationDescriptor(descriptor.GetAddressOf()),"MP4_PRESENTATION_DESCRIPTOR_FAILED");
    DWORD count{};
    hr(descriptor->GetStreamDescriptorCount(&count),"MP4_STREAM_COUNT_FAILED");
    require(count==1,"SILENT_FIXTURE_UNEXPECTED_TRACK_COUNT");
    ComPtr<IMFAttributes> attrs;
    hr(MFCreateAttributes(attrs.GetAddressOf(),2),"SOURCE_READER_ATTRIBUTES_FAILED");
    hr(attrs->SetUINT32(MF_READWRITE_DISABLE_CONVERTERS,TRUE),"SOURCE_READER_DISABLE_CONVERTERS_FAILED");
    hr(attrs->SetUINT32(MF_SOURCE_READER_DISCONNECT_MEDIASOURCE_ON_SHUTDOWN,TRUE),"SOURCE_READER_OWNERSHIP_FAILED");
    ComPtr<IMFSourceReader> reader;
    // Already-created fixed source: do NOT use MFCreateSourceReaderFromByteStream or URL.
    hr(MFCreateSourceReaderFromMediaSource(source.Get(),attrs.Get(),reader.GetAddressOf()),"FIXED_SOURCE_READER_FAILED");
    ComPtr<IMFMediaType> compressed;
    hr(reader->GetNativeMediaType(kFirstVideoStream,0,compressed.GetAddressOf()),"NATIVE_H264_TYPE_FAILED");
    GUID major{}, subtype{};
    hr(compressed->GetGUID(MF_MT_MAJOR_TYPE,&major),"NATIVE_MAJOR_TYPE_FAILED");
    hr(compressed->GetGUID(MF_MT_SUBTYPE,&subtype),"NATIVE_SUBTYPE_FAILED");
    require(major==MFMediaType_Video && subtype==MFVideoFormat_H264,"NATIVE_NOT_EXPECTED_H264");
    UINT32 width{}, height{};
    hr(MFGetAttributeSize(compressed.Get(),MF_MT_FRAME_SIZE,&width,&height),"NATIVE_H264_GEOMETRY_FAILED");
    require(width==96 && height==64,"NATIVE_H264_GEOMETRY_MISMATCH");
    hr(reader->SetCurrentMediaType(kFirstVideoStream,nullptr,compressed.Get()),"COMPRESSED_SOURCE_READER_TYPE_FAILED");
    ComPtr<IMFMediaType> currentType;
    hr(reader->GetCurrentMediaType(kFirstVideoStream,currentType.GetAddressOf()),"SOURCE_READER_CURRENT_TYPE_FAILED");
    hr(currentType->GetGUID(MF_MT_SUBTYPE,&subtype),"SOURCE_READER_CURRENT_SUBTYPE_FAILED");
    require(subtype==MFVideoFormat_H264,"SOURCE_READER_IMPLICIT_DECODE_REJECTED");
    std::cout << "R6_FIXED_MP4_HANDLER_NULL_URL_READONLY_STREAM=PASS; COMPRESSED_H264=PASS; AUDIO_TRACKS=0\n";

    auto decoder=h264.create<IMFTransform>(kH264Decoder);
    hr(decoder->SetInputType(0,compressed.Get(),0),"FIXED_H264_INPUT_TYPE_FAILED");
    selectNv12(decoder.Get());
    hr(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0),"H264_BEGIN_STREAM_FAILED");
    hr(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0),"H264_START_STREAM_FAILED");
    std::vector<Decoded> decoded;
    auto drain=[&]{
        Decoded frame{};
        while (decoded.size()<2 && takeFrame(decoder.Get(),frame))
            decoded.push_back(frame);
    };
    for (int i=0;i<24 && decoded.size()<2;++i) {
        DWORD index{}, flags{}; LONGLONG time{};
        ComPtr<IMFSample> sample;
        hr(reader->ReadSample(kFirstVideoStream,0,&index,&flags,&time,sample.GetAddressOf()),
           "H264_COMPRESSED_SAMPLE_READ_FAILED");
        if (sample) {
            HRESULT status=decoder->ProcessInput(0,sample.Get(),0);
            if (status==MF_E_NOTACCEPTING) { drain(); status=decoder->ProcessInput(0,sample.Get(),0); }
            hr(status,"FIXED_H264_PROCESS_INPUT_FAILED");
            drain();
        }
        if (flags&MF_SOURCE_READERF_ENDOFSTREAM) {
            hr(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM,0),"H264_END_STREAM_FAILED");
            hr(decoder->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN,0),"H264_DRAIN_FAILED");
            drain(); break;
        }
    }
    require(decoded.size()==2 && decoded[0].time>=0 && decoded[1].time>decoded[0].time
            && decoded[0].digest!=decoded[1].digest,"H264_MOVING_FRAME_TIME_PROOF_MISSING");
    hr(decoder->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH,0),"H264_FLUSH_FAILED");
    hr(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING,0),"H264_END_STREAMING_FAILED");
    decoder.Reset();
    reader.Reset();
    hr(source->Shutdown(),"MP4_SOURCE_SHUTDOWN_FAILED");
    source.Reset(); stream.Reset(); memory.Reset();
    std::cout << "R6_FIXED_MICROSOFT_H264_REAL_DECODE=PASS; NV12_FRAMES=2; TIMESTAMPS_INCREASING=PASS; "
                 "FIXED_HANDLER_NULL_URL=TRUE; MF_LITE=TRUE; DISPLAY=UNVERIFIED; AUDIO=UNVERIFIED\n";
}
}
int wmain(int argc,wchar_t** argv) {
    try {
        require(argc==2,"FIXTURE_ARGUMENT_REQUIRED");
        prove(argv[1]);
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "R6_MF_FEASIBILITY_FAILED: " << error.what() << "\n";
        return 2;
    }
}
