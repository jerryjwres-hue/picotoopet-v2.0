// Test-only in-process CPU drawing proof. No MediaSession/EVR, playback helper,
// arbitrary input, audio, network, third-party codec, screen capture or product.
// Compile only the verified earlier stream/source/fixed-decoder helper prefix.
#include "r6_fixed_readonly_helpers.inc"
#include <chrono>
#include <string>

namespace {
constexpr BYTE kEmbeddedSilentChart[] = {
#include "r6_embedded_silent_fixture.inc"
};
static_assert(sizeof(kEmbeddedSilentChart)==kFixtureBytes);
constexpr DWORD kW=96, kH=64;
constexpr DWORD kNv12Bytes=kW*kH*3/2;
constexpr DWORD kBgraBytes=kW*kH*4;
constexpr LONGLONG kFrameStep=1000000; // 10fps, 100ns units.
using Clock=std::chrono::steady_clock;

void emit(DWORD channel,const std::string& message) {
    const auto h=GetStdHandle(channel);
    if(!h || h==INVALID_HANDLE_VALUE) return;
    if(message.size()>4096) return;
    DWORD written{};
    WriteFile(h,message.data(),static_cast<DWORD>(message.size()),&written,nullptr);
}

struct Frame {
    LONGLONG pts{};
    Bytes pixels;
    std::uint64_t digest{};
};
std::uint64_t digestColor(const Bytes& bgra) {
    require(bgra.size()==kBgraBytes,"CPU_BGRA_FRAME_BYTE_SIZE");
    BYTE low=255,high=0;
    std::uint64_t value=1469598103934665603ULL;
    for(DWORD i=0;i<kBgraBytes;i+=4) {
        for(DWORD c=0;c<3;++c) {
            const BYTE b=bgra[i+c];
            low=std::min(low,b); high=std::max(high,b);
            value=(value^b)*1099511628211ULL;
        }
    }
    require(high-low>16,"CPU_BGRA_BLANK_FRAME");
    return value;
}
BYTE clampColor(int value) {
    return static_cast<BYTE>(std::clamp(value,0,255));
}
Bytes cpuNv12ToBgra(const Bytes& yuv) {
    require(yuv.size()==kNv12Bytes,"CPU_NV12_PACKED_SIZE");
    Bytes output(kBgraBytes);
    // This fixed synthetic chart only: limited-range BT.601 CPU conversion.
    // Product must honor the admitted actual video's range/color metadata.
    for(DWORD y=0;y<kH;++y) {
        for(DWORD x=0;x<kW;++x) {
            const int yy=static_cast<int>(yuv[y*kW+x])-16;
            const DWORD chroma=kW*kH+(y/2)*kW+(x/2)*2;
            const int u=static_cast<int>(yuv[chroma])-128;
            const int v=static_cast<int>(yuv[chroma+1])-128;
            const DWORD out=(y*kW+x)*4;
            output[out]=clampColor((298*yy+516*u+128)/256);
            output[out+1]=clampColor((298*yy-100*u-208*v+128)/256);
            output[out+2]=clampColor((298*yy+409*v+128)/256);
            output[out+3]=255;
        }
    }
    return output;
}

Bytes packedNv12(IMFSample* sample) {
    DWORD count{};
    hr(sample->GetBufferCount(&count),"H264_SAMPLE_BUFFER_COUNT_FAILED");
    require(count>0 && count<=4,"H264_SAMPLE_BUFFER_COUNT_UNEXPECTED");
    ComPtr<IMFMediaBuffer> buffer;
    hr(sample->ConvertToContiguousBuffer(buffer.GetAddressOf()),"H264_CONTIGUOUS_BUFFER_FAILED");
    Bytes packed(kNv12Bytes);
    ComPtr<IMF2DBuffer> twoD;
    if(SUCCEEDED(buffer.As(&twoD))) {
        DWORD length{};
        hr(twoD->GetContiguousLength(&length),"H264_2D_PACKED_LENGTH_FAILED");
        require(length==kNv12Bytes,"H264_2D_PACKED_LENGTH_UNEXPECTED");
        // Documented removal of actual stride/padding; never index an assumed pitch.
        hr(twoD->ContiguousCopyTo(packed.data(),kNv12Bytes),"H264_2D_PACKED_COPY_FAILED");
    } else {
        BYTE* raw{}; DWORD capacity{},length{};
        hr(buffer->Lock(&raw,&capacity,&length),"H264_LINEAR_LOCK_FAILED");
        const bool valid=raw&&length==kNv12Bytes&&capacity>=length;
        if(valid) std::memcpy(packed.data(),raw,length);
        hr(buffer->Unlock(),"H264_LINEAR_UNLOCK_FAILED");
        require(valid,"H264_LINEAR_PACKED_LENGTH_UNEXPECTED");
    }
    return packed;
}

bool takeCpuFrame(IMFTransform* decoder,Frame& frame) {
    for(int change=0;change<3;++change) {
        MFT_OUTPUT_STREAM_INFO info{};
        hr(decoder->GetOutputStreamInfo(0,&info),"H264_OUTPUT_STREAM_INFO_FAILED");
        ComPtr<IMFSample> storage;
        if((info.dwFlags&MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)==0) {
            hr(MFCreateSample(storage.GetAddressOf()),"H264_OUTPUT_SAMPLE_CREATE_FAILED");
            ComPtr<IMFMediaBuffer> buffer;
            const DWORD size=std::max<DWORD>(info.cbSize,kNv12Bytes);
            require(size<1024u*1024u,"H264_OUTPUT_BUFFER_OVERSIZE");
            if(info.cbAlignment) {
                hr(MFCreateAlignedMemoryBuffer(size,info.cbAlignment-1,buffer.GetAddressOf()),"H264_ALIGNED_BUFFER_FAILED");
            } else {
                hr(MFCreateMemoryBuffer(size,buffer.GetAddressOf()),"H264_MEMORY_BUFFER_FAILED");
            }
            hr(storage->AddBuffer(buffer.Get()),"H264_OUTPUT_ATTACH_BUFFER_FAILED");
        }
        MFT_OUTPUT_DATA_BUFFER output{};
        output.dwStreamID=0;
        output.pSample=storage.Get();
        DWORD flags{};
        const auto status=decoder->ProcessOutput(0,1,&output,&flags);
        if(output.pEvents) output.pEvents->Release();
        ComPtr<IMFSample> provided;
        if(output.pSample && output.pSample!=storage.Get()) provided.Attach(output.pSample);
        if(status==MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
        if(status==MF_E_TRANSFORM_STREAM_CHANGE) { selectNv12(decoder);continue; }
        hr(status,"H264_PROCESS_OUTPUT_FAILED");
        require(output.pSample!=nullptr,"H264_OUTPUT_SAMPLE_MISSING");
        hr(output.pSample->GetSampleTime(&frame.pts),"H264_OUTPUT_TIMESTAMP_MISSING");
        frame.pixels=cpuNv12ToBgra(packedNv12(output.pSample));
        frame.digest=digestColor(frame.pixels);
        return true;
    }
    throw std::runtime_error("H264_OUTPUT_FORMAT_UNSTABLE");
}

std::vector<Frame> decodeEmbeddedChart() {
    ComLifetime com; MfLifetime mf;
    FixedSystemModule mp4(L"mfmp4srcsnk.dll"), h264(L"msmpeg2vdec.dll");
    auto handler=mp4.create<IMFByteStreamHandler>(kMp4Handler);
    auto admitted=std::make_shared<const Bytes>(std::begin(kEmbeddedSilentChart),std::end(kEmbeddedSilentChart));
    ComPtr<IStream> memory;
    memory.Attach(new ReadOnlyMemory(admitted));
    admitted.reset();
    ULONG changed=99; BYTE dummy{};
    require(memory->Write(&dummy,1,&changed)==STG_E_ACCESSDENIED&&changed==0,"STREAM_WRITE_NOT_REJECTED");
    ComPtr<IMFByteStream> stream;
    hr(MFCreateMFByteStreamOnStream(memory.Get(),stream.GetAddressOf()),"MF_READONLY_STREAM_WRAPPER_FAILED");
    DWORD caps{}; QWORD length{};
    hr(stream->GetCapabilities(&caps),"MF_STREAM_CAPABILITIES_FAILED");
    hr(stream->GetLength(&length),"MF_STREAM_LENGTH_FAILED");
    require((caps&MFBYTESTREAM_IS_READABLE)&&(caps&MFBYTESTREAM_IS_SEEKABLE)&&
            !(caps&MFBYTESTREAM_IS_REMOTE)&&!(caps&MFBYTESTREAM_IS_WRITABLE)&&length==kFixtureBytes,
            "FIXED_EMBEDDED_STREAM_NOT_READONLY_LOCAL");
    auto source=openSource(handler.Get(),stream.Get());
    struct SourceShutdown { IMFMediaSource* p; ~SourceShutdown(){ if(p) p->Shutdown(); } } cleanup{source.Get()};
    ComPtr<IMFPresentationDescriptor> descriptor;
    hr(source->CreatePresentationDescriptor(descriptor.GetAddressOf()),"MP4_PRESENTATION_DESCRIPTOR_FAILED");
    DWORD tracks{};
    hr(descriptor->GetStreamDescriptorCount(&tracks),"MP4_TRACK_COUNT_FAILED");
    require(tracks==1,"SILENT_CHART_UNEXPECTED_TRACK_COUNT");
    ComPtr<IMFAttributes> attrs;
    hr(MFCreateAttributes(attrs.GetAddressOf(),3),"SOURCE_READER_ATTRIBUTES_FAILED");
    hr(attrs->SetUINT32(MF_READWRITE_DISABLE_CONVERTERS,TRUE),"SOURCE_READER_DISABLE_CONVERTERS_FAILED");
    hr(attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS,FALSE),"SOURCE_READER_HARDWARE_TRANSFORMS_DISABLED_FAILED");
    hr(attrs->SetUINT32(MF_SOURCE_READER_DISCONNECT_MEDIASOURCE_ON_SHUTDOWN,TRUE),"SOURCE_READER_OWNERSHIP_FAILED");
    ComPtr<IMFSourceReader> reader;
    hr(MFCreateSourceReaderFromMediaSource(source.Get(),attrs.Get(),reader.GetAddressOf()),"FIXED_SOURCE_READER_FAILED");
    ComPtr<IMFMediaType> compressed;
    hr(reader->GetNativeMediaType(kFirstVideoStream,0,compressed.GetAddressOf()),"NATIVE_H264_TYPE_FAILED");
    GUID major{},subtype{}; UINT32 w{},h{},rateN{},rateD{};
    hr(compressed->GetGUID(MF_MT_MAJOR_TYPE,&major),"NATIVE_MAJOR_TYPE_FAILED");
    hr(compressed->GetGUID(MF_MT_SUBTYPE,&subtype),"NATIVE_SUBTYPE_FAILED");
    hr(MFGetAttributeSize(compressed.Get(),MF_MT_FRAME_SIZE,&w,&h),"NATIVE_H264_GEOMETRY_FAILED");
    hr(MFGetAttributeRatio(compressed.Get(),MF_MT_FRAME_RATE,&rateN,&rateD),"NATIVE_H264_RATE_FAILED");
    require(major==MFMediaType_Video&&subtype==MFVideoFormat_H264&&w==kW&&h==kH&&
            rateD!=0&&static_cast<std::uint64_t>(rateN)==10ull*rateD,"NATIVE_COMPRESSED_TYPE_UNEXPECTED");
    hr(reader->SetCurrentMediaType(kFirstVideoStream,nullptr,compressed.Get()),"COMPRESSED_SOURCE_READER_TYPE_FAILED");
    ComPtr<IMFMediaType> current;
    hr(reader->GetCurrentMediaType(kFirstVideoStream,current.GetAddressOf()),"COMPRESSED_SOURCE_READER_CURRENT_FAILED");
    hr(current->GetGUID(MF_MT_SUBTYPE,&subtype),"COMPRESSED_SOURCE_READER_SUBTYPE_FAILED");
    require(subtype==MFVideoFormat_H264,"IMPLICIT_SOURCE_READER_DECODE_REJECTED");
    auto decoder=h264.create<IMFTransform>(kH264Decoder);
    hr(decoder->SetInputType(0,compressed.Get(),0),"FIXED_H264_INPUT_TYPE_FAILED");
    selectNv12(decoder.Get()); // fixed System32 software MFT; no D3D manager or codec resolver.
    hr(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0),"H264_BEGIN_STREAM_FAILED");
    hr(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0),"H264_START_STREAM_FAILED");
    std::vector<Frame> frames;
    auto drain=[&] {
        for(int i=0;i<16;++i){
            Frame frame{};
            if(!takeCpuFrame(decoder.Get(),frame)) return;
            require(frames.size()<10,"FIXTURE_DECODE_TOO_MANY_FRAMES");
            frames.push_back(std::move(frame));
        }
        throw std::runtime_error("H264_BOUNDED_OUTPUT_DRAIN_EXCEEDED");
    };
    bool eos=false;
    for(int i=0;i<24&&!eos;++i) {
        DWORD index{},flags{}; LONGLONG time{};
        ComPtr<IMFSample> sample;
        hr(reader->ReadSample(kFirstVideoStream,0,&index,&flags,&time,sample.GetAddressOf()),"H264_COMPRESSED_READ_FAILED");
        if(sample) {
            auto status=decoder->ProcessInput(0,sample.Get(),0);
            if(status==MF_E_NOTACCEPTING){drain();status=decoder->ProcessInput(0,sample.Get(),0);}
            hr(status,"H264_COMPRESSED_PROCESS_INPUT_FAILED"); drain();
        }
        if(flags&MF_SOURCE_READERF_ENDOFSTREAM){
            hr(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM,0),"H264_END_STREAM_FAILED");
            hr(decoder->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN,0),"H264_DRAIN_FAILED");
            drain(); eos=true;
        }
    }
    require(eos&&frames.size()==10,"FIXTURE_EXACT_TEN_DECODED_FRAMES_NOT_PROVEN");
    for(std::size_t i=0;i<frames.size();++i)
        require(frames[i].pts==static_cast<LONGLONG>(i)*kFrameStep,"FIXTURE_DECODE_PTS_NOT_EXACT");
    require(frames.front().digest!=frames.back().digest,"FIXTURE_DECODE_PIXEL_CHANGE_NOT_PROVEN");
    hr(decoder->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH,0),"H264_FLUSH_FAILED");
    hr(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING,0),"H264_END_STREAMING_FAILED");
    decoder.Reset(); reader.Reset();
    hr(source->Shutdown(),"FIXED_SOURCE_SHUTDOWN_FAILED"); cleanup.p=nullptr;
    source.Reset();stream.Reset();memory.Reset();
    return frames;
}

struct PaintState {
    const Frame* pending{};
    DWORD painted{};
    std::uint64_t lastDigest{};
    LONGLONG lastPts=-1;
    Clock::time_point paintTime{};
    bool failed=false,closed=false;
};
constexpr wchar_t kWindowClass[]=L"PicotooPetR6OwnCpuDrawDiagnostic";
LRESULT CALLBACK cpuWndProc(HWND hwnd,UINT message,WPARAM w,LPARAM l) noexcept {
    if(message==WM_NCCREATE) {
        const auto create=reinterpret_cast<const CREATESTRUCTW*>(l);
        if(!create||!create->lpCreateParams) return FALSE;
        SetWindowLongPtrW(hwnd,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(create->lpCreateParams));
        return TRUE;
    }
    auto state=reinterpret_cast<PaintState*>(GetWindowLongPtrW(hwnd,GWLP_USERDATA));
    if(message==WM_CLOSE) {if(state)state->closed=true; DestroyWindow(hwnd); return 0;}
    if(message==WM_DESTROY) {if(state)state->closed=true; PostQuitMessage(0);return 0;}
    if(message==WM_PAINT){
        PAINTSTRUCT paint{};
        HDC dc=BeginPaint(hwnd,&paint);
        if(state&&state->pending){
            const Frame& frame=*state->pending;
            RECT rect{};
            BITMAPINFO info{};
            info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
            info.bmiHeader.biWidth=static_cast<LONG>(kW);
            info.bmiHeader.biHeight=-static_cast<LONG>(kH);
            info.bmiHeader.biPlanes=1;
            info.bmiHeader.biBitCount=32;
            info.bmiHeader.biCompression=BI_RGB;
            info.bmiHeader.biSizeImage=kBgraBytes;
            if(!dc||!GetClientRect(hwnd,&rect)||frame.pixels.size()!=kBgraBytes||
               rect.right<=0||rect.bottom<=0) state->failed=true;
            else {
                // Draw only this diagnostic's immutable synthetic pixels to its HWND.
                // Never read the physical desktop or someone else's window.
                int rows=StretchDIBits(dc,0,0,rect.right,rect.bottom,0,0,
                    static_cast<int>(kW),static_cast<int>(kH),frame.pixels.data(),
                    &info,DIB_RGB_COLORS,SRCCOPY);
                if(rows<=0 || !GdiFlush()) state->failed=true;
                else {
                    state->painted++;
                    state->lastPts=frame.pts;
                    state->lastDigest=frame.digest;
                    state->paintTime=Clock::now();
                }
            }
        }
        if(dc)EndPaint(hwnd,&paint);
        return 0;
    }
    return DefWindowProcW(hwnd,message,w,l);
}
struct CpuOwnWindow {
    HINSTANCE instance=GetModuleHandleW(nullptr);
    HWND hwnd{};
    explicit CpuOwnWindow(PaintState& state){
        WNDCLASSEXW cls{};
        cls.cbSize=sizeof(cls);cls.hInstance=instance;cls.lpfnWndProc=cpuWndProc;
        cls.lpszClassName=kWindowClass;cls.hbrBackground=GetSysColorBrush(COLOR_WINDOW);
        require(RegisterClassExW(&cls)!=0,"CPU_OWN_WINDOW_REGISTER_FAILED");
        constexpr DWORD style=WS_OVERLAPPED|WS_CAPTION|WS_SYSMENU;
        constexpr DWORD ex=WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW;
        RECT rect{0,0,384,256};
        require(AdjustWindowRectEx(&rect,style,FALSE,ex)!=FALSE,"CPU_OWN_WINDOW_RECT_FAILED");
        hwnd=CreateWindowExW(ex,kWindowClass,L"PicotooPet - silent CPU drawing diagnostic",style,
            CW_USEDEFAULT,CW_USEDEFAULT,rect.right-rect.left,rect.bottom-rect.top,
            nullptr,nullptr,instance,&state);
        require(hwnd!=nullptr,"CPU_OWN_WINDOW_CREATE_FAILED");
        ShowWindow(hwnd,SW_SHOWNOACTIVATE);
        require(IsWindowVisible(hwnd)!=FALSE,"CPU_OWN_WINDOW_NOT_VISIBLE");
        UpdateWindow(hwnd);
    }
    ~CpuOwnWindow(){if(hwnd&&IsWindow(hwnd))DestroyWindow(hwnd);UnregisterClassW(kWindowClass,instance);}
    CpuOwnWindow(const CpuOwnWindow&)=delete; CpuOwnWindow& operator=(const CpuOwnWindow&)=delete;
};
void pump(PaintState& state){
    MSG message{};
    for(int n=0;n<128&&PeekMessageW(&message,nullptr,0,0,PM_REMOVE);++n) {
        if(message.message==WM_QUIT) state.closed=true;
        else {TranslateMessage(&message);DispatchMessageW(&message);}
    }
    require(!state.closed&&!state.failed,"CPU_OWN_WINDOW_CANCELLED_OR_PAINT_FAILED");
}

void renderFrames(const std::vector<Frame>& frames) {
    require(frames.size()==10,"CPU_RENDER_FRAME_COUNT_UNEXPECTED");
    PaintState state{};
    CpuOwnWindow window(state);
    const auto epoch=Clock::now();
    std::vector<LONGLONG> paintedPts,paintedMillis;
    std::vector<std::uint64_t> paintedDigest;
    for(const auto& frame:frames) {
        const auto target=epoch+std::chrono::nanoseconds(frame.pts*100);
        while(Clock::now()<target){pump(state);Sleep(2);}
        const DWORD old=state.painted;
        state.pending=&frame;
        require(InvalidateRect(window.hwnd,nullptr,FALSE)!=FALSE,"CPU_INVALIDATE_OWN_WINDOW_FAILED");
        require(UpdateWindow(window.hwnd)!=FALSE,"CPU_UPDATE_OWN_WINDOW_FAILED");
        require(!state.failed&&!state.closed&&state.painted>old&&state.lastPts==frame.pts&&
                state.lastDigest==frame.digest,"CPU_ACTUAL_WM_PAINT_NOT_PROVEN");
        const auto elapsed=std::chrono::duration_cast<std::chrono::milliseconds>(state.paintTime-epoch).count();
        const LONGLONG expectedMs=frame.pts/10000;
        require(elapsed>=expectedMs&&elapsed<=expectedMs+180,"CPU_ACTUAL_RENDER_PACING_OUT_OF_BOUND");
        paintedPts.push_back(state.lastPts);paintedMillis.push_back(elapsed);paintedDigest.push_back(state.lastDigest);
        state.pending=nullptr;
    }
    const auto end=epoch+std::chrono::seconds(1);
    while(Clock::now()<end){pump(state);Sleep(2);}
    require(paintedPts.size()==10&&paintedDigest.front()!=paintedDigest.back(),"CPU_PAINTED_REAL_MOVING_CONTENT_NOT_PROVEN");
    for(std::size_t i=1;i<paintedPts.size();++i)
        require(paintedPts[i]>paintedPts[i-1]&&paintedMillis[i]>paintedMillis[i-1],"CPU_PAINT_PTS_OR_CLOCK_NOT_INCREASING");
    require(DestroyWindow(window.hwnd)!=FALSE&&!IsWindow(window.hwnd),"CPU_OWN_WINDOW_CLOSE_FAILED");
    emit(STD_OUTPUT_HANDLE,"R6_FIXED_LOCAL_CPU_GDI_RENDER=PASS; DECODED_NV12_FRAMES=10; CPU_BGRA_FRAMES=10; OWN_WM_PAINT=10; MOVING_PIXELS=PASS; PTS_AND_PACING=PASS; OWN_WINDOW_CLOSED=PASS; MF_LITE=TRUE; NULL_URL=TRUE; NO_MEDIA_SESSION; NO_EVR; AUDIO=UNVERIFIED; SYNTHETIC_ONLY; NOT_PRODUCT\n");
    emit(STD_OUTPUT_HANDLE,"R6_CPU_PAINTED_PTS_100NS="+std::to_string(paintedPts.front())+","+std::to_string(paintedPts.back())+
        "; CLOCK_MS="+std::to_string(paintedMillis.front())+","+std::to_string(paintedMillis.back())+"\n");
}
}
int WINAPI wWinMain(HINSTANCE,HINSTANCE,PWSTR arguments,int) {
    try {
        require(arguments && *arguments==L'\0',"CPU_DIAGNOSTIC_REJECTS_ALL_ARGUMENTS");
        require(SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)!=FALSE,"SYSTEM_DLL_SEARCH_RESTRICTION_FAILED");
        auto frames=decodeEmbeddedChart();
        renderFrames(frames);
        return 0;
    }catch(const std::exception& e){
        emit(STD_ERROR_HANDLE,std::string("R6_FIXED_CPU_RENDER_FEASIBILITY_FAILED: ")+e.what()+"\n");
        return 2;
    }
}
