// Test-only diagnostic, NOT a product app/helper. Compiled-in public silent chart only.
// Reuse only the immutable stream, exact fixed source and fixed H264 factory
// of the prior decoder proof. The hosted compiler extracts the independently
// pinned helper prefix; the old filename-based fixture entry is NOT compiled.
#include "r6_fixed_readonly_helpers.inc"
#include <evr.h>

namespace {
// Generated at hosted compile time from the exact SHA256-pinned silent fixture.
constexpr BYTE kEmbeddedSilentChart[] = {
#include "r6_embedded_silent_fixture.inc"
};
static_assert(sizeof(kEmbeddedSilentChart)==kFixtureBytes);
constexpr DWORD kObserveMs=10000;
constexpr wchar_t kWindowClass[]=L"PicotooPetR6SyntheticDisplayDiagnostic";
constexpr LONGLONG kSecond=10000000;

void pumpOwnWindow() {
    MSG msg{};
    while (PeekMessageW(&msg,nullptr,0,0,PM_REMOVE)) {
        if (msg.message==WM_QUIT) throw std::runtime_error("DIAGNOSTIC_WINDOW_CLOSED");
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
}
LRESULT CALLBACK displayWndProc(HWND wnd,UINT msg,WPARAM w,LPARAM l) {
    if (msg==WM_CLOSE) { DestroyWindow(wnd); return 0; }
    if (msg==WM_DESTROY) { PostQuitMessage(0); return 0; }
    return DefWindowProcW(wnd,msg,w,l);
}
struct OwnDisplayWindow {
    HINSTANCE instance=GetModuleHandleW(nullptr);
    HWND hwnd{};
    OwnDisplayWindow() {
        WNDCLASSEXW cls{};
        cls.cbSize=sizeof(cls); cls.hInstance=instance; cls.lpfnWndProc=displayWndProc;
        cls.lpszClassName=kWindowClass; cls.hbrBackground=GetSysColorBrush(COLOR_WINDOW);
        require(RegisterClassExW(&cls)!=0,"OWN_DIAGNOSTIC_WINDOW_REGISTER_FAILED");
        RECT rectangle{0,0,384,256};
        constexpr DWORD style=WS_OVERLAPPED|WS_CAPTION|WS_SYSMENU;
        constexpr DWORD ex=WS_EX_TOOLWINDOW|WS_EX_NOACTIVATE;
        require(AdjustWindowRectEx(&rectangle,style,FALSE,ex)!=FALSE,"OWN_DIAGNOSTIC_RECT_FAILED");
        hwnd=CreateWindowExW(ex,kWindowClass,L"PicotooPet R6 - silent synthetic playback test",
                           style,CW_USEDEFAULT,CW_USEDEFAULT,rectangle.right-rectangle.left,
                           rectangle.bottom-rectangle.top,nullptr,nullptr,instance,nullptr);
        require(hwnd!=nullptr,"OWN_DIAGNOSTIC_WINDOW_CREATE_FAILED");
        ShowWindow(hwnd,SW_SHOWNOACTIVATE);
        UpdateWindow(hwnd);
        require(IsWindowVisible(hwnd)!=FALSE,"OWN_DIAGNOSTIC_WINDOW_NOT_VISIBLE");
    }
    ~OwnDisplayWindow() {
        if (hwnd && IsWindow(hwnd)) DestroyWindow(hwnd);
        UnregisterClassW(kWindowClass,instance);
    }
    OwnDisplayWindow(const OwnDisplayWindow&)=delete;
    OwnDisplayWindow& operator=(const OwnDisplayWindow&)=delete;
};

struct MediaEventData {
    MediaEventType type=MEUnknown;
    ComPtr<IMFMediaEvent> event;
};
bool pollSessionEvent(IMFMediaSession* session,MediaEventData& data) {
    data.event.Reset();
    const HRESULT result=session->GetEvent(MF_EVENT_FLAG_NO_WAIT,data.event.GetAddressOf());
    if (result==MF_E_NO_EVENTS_AVAILABLE) return false;
    hr(result,"MEDIA_SESSION_EVENT_READ_FAILED");
    hr(data.event->GetType(&data.type),"MEDIA_SESSION_EVENT_TYPE_FAILED");
    HRESULT status{};
    hr(data.event->GetStatus(&status),"MEDIA_SESSION_EVENT_STATUS_READ_FAILED");
    hr(status,"MEDIA_SESSION_EVENT_STATUS_FAILED");
    require(data.type!=MEError,"MEDIA_SESSION_MEERROR");
    return true;
}

struct SessionResources {
    ComPtr<IMFMediaSource> source;
    ComPtr<IMFMediaSession> session;
    ComPtr<IMFActivate> activate;
    ComPtr<IMFMediaSink> sink;
    bool closed=false;
    void closeChecked() {
        require(session.Get()!=nullptr,"MEDIA_SESSION_MISSING_AT_CLOSE");
        hr(session->Close(),"MEDIA_SESSION_CLOSE_FAILED");
        const auto deadline=GetTickCount64()+kObserveMs;
        while (GetTickCount64()<deadline && !closed) {
            pumpOwnWindow();
            MediaEventData data{};
            while (pollSessionEvent(session.Get(),data)) {
                if (data.type==MESessionClosed) { closed=true; break; }
            }
            if (!closed) Sleep(10);
        }
        require(closed,"MEDIA_SESSION_CLOSE_EVENT_TIMEOUT");
        // Caller-created fixed source and activation also get explicit shutdown.
        const auto sourceStatus=source->Shutdown();
        require(SUCCEEDED(sourceStatus)||sourceStatus==MF_E_SHUTDOWN,"MP4_SOURCE_SHUTDOWN_FAILED");
        hr(session->Shutdown(),"MEDIA_SESSION_SHUTDOWN_FAILED");
        session.Reset();
        const auto sinkStatus=activate->ShutdownObject();
        require(SUCCEEDED(sinkStatus)||sinkStatus==MF_E_SHUTDOWN,"EVR_ACTIVATION_SHUTDOWN_FAILED");
        sink.Reset(); activate.Reset(); source.Reset();
    }
    ~SessionResources() {
        // On any earlier failure, cancel only this diagnostic's own components.
        if (session) session->Shutdown();
        if (source) source->Shutdown();
        if (activate) activate->ShutdownObject();
    }
};

ComPtr<IMFTopologyNode> makeNode(MF_TOPOLOGY_TYPE kind) {
    ComPtr<IMFTopologyNode> node;
    hr(MFCreateTopologyNode(kind,node.GetAddressOf()),"EXPLICIT_TOPOLOGY_NODE_CREATE_FAILED");
    hr(node->SetUINT32(MF_TOPONODE_CONNECT_METHOD,MF_CONNECT_DIRECT),"EXPLICIT_DIRECT_CONNECTION_REQUIRED");
    return node;
}
bool sameObject(IUnknown* expected,IUnknown* obtained) {
    if (!expected||!obtained) return false;
    ComPtr<IUnknown> a,b;
    hr(expected->QueryInterface(IID_PPV_ARGS(a.GetAddressOf())),"TOPOLOGY_EXPECTED_IDENTITY_FAILED");
    hr(obtained->QueryInterface(IID_PPV_ARGS(b.GetAddressOf())),"TOPOLOGY_ACTUAL_IDENTITY_FAILED");
    return a.Get()==b.Get();
}
ComPtr<IMFTopologyNode> exactNode(IMFTopology* full,IMFTopologyNode* expected,MF_TOPOLOGY_TYPE type) {
    TOPOID id{};
    hr(expected->GetTopoNodeID(&id),"EXPECTED_NODE_ID_FAILED");
    ComPtr<IMFTopologyNode> result;
    hr(full->GetNodeByID(id,result.GetAddressOf()),"ACTUAL_NODE_ID_FAILED");
    MF_TOPOLOGY_TYPE actualType{};
    hr(result->GetNodeType(&actualType),"ACTUAL_NODE_KIND_FAILED");
    require(actualType==type,"ACTUAL_NODE_KIND_CHANGED");
    return result;
}
void validateLink(IMFTopologyNode* start,IMFTopologyNode* end) {
    DWORD input{};
    ComPtr<IMFTopologyNode> got;
    hr(start->GetOutput(0,got.GetAddressOf(),&input),"FULL_TOPOLOGY_LINK_MISSING");
    TOPOID expected{}, actual{};
    hr(end->GetTopoNodeID(&expected),"FULL_TOPOLOGY_EXPECTED_LINK_ID_FAILED");
    hr(got->GetTopoNodeID(&actual),"FULL_TOPOLOGY_ACTUAL_LINK_ID_FAILED");
    require(input==0 && expected==actual,"FULL_TOPOLOGY_LINK_CHANGED");
}
void validateFullTopology(IMFMediaSession* session,IMFTopology* requested,
                          IMFTopologyNode* src,IMFTopologyNode* dec,IMFTopologyNode* dst,
                          IMFMediaSource* source,IMFTransform* decoder,IMFStreamSink* streamSink) {
    TOPOID id{};
    hr(requested->GetTopologyID(&id),"EXPECTED_TOPOLOGY_ID_FAILED");
    ComPtr<IMFTopology> full;
    hr(session->GetFullTopology(0,id,full.GetAddressOf()),"ACTUAL_FULL_TOPOLOGY_UNAVAILABLE");
    WORD count{};
    hr(full->GetNodeCount(&count),"ACTUAL_FULL_TOPOLOGY_COUNT_FAILED");
    require(count==3,"IMPLICIT_TOPOLOGY_NODE_REJECTED");
    auto s=exactNode(full.Get(),src,MF_TOPOLOGY_SOURCESTREAM_NODE);
    auto d=exactNode(full.Get(),dec,MF_TOPOLOGY_TRANSFORM_NODE);
    auto t=exactNode(full.Get(),dst,MF_TOPOLOGY_OUTPUT_NODE);
    ComPtr<IUnknown> a,b,c;
    hr(s->GetUnknown(MF_TOPONODE_SOURCE,IID_PPV_ARGS(a.GetAddressOf())),"ACTUAL_SOURCE_IDENTITY_FAILED");
    hr(d->GetObject(b.GetAddressOf()),"ACTUAL_DECODER_IDENTITY_FAILED");
    hr(t->GetObject(c.GetAddressOf()),"ACTUAL_SINK_IDENTITY_FAILED");
    require(sameObject(source,a.Get())&&sameObject(decoder,b.Get())&&sameObject(streamSink,c.Get()),
            "ACTUAL_TOPOLOGY_COMPONENT_SUBSTITUTED");
    validateLink(s.Get(),d.Get()); validateLink(d.Get(),t.Get());
}

struct RenderFrame { LONGLONG time=-1; LONGLONG clock=-1; std::uint64_t digest{}; };
// The EVR's own final composited image, never the user desktop or another window.
bool currentRenderedFrame(IMFVideoDisplayControl* display,IMFPresentationClock* clock,RenderFrame& frame) {
    BITMAPINFOHEADER hdr{}; hdr.biSize=sizeof(hdr);
    BYTE* raw{}; DWORD length{}; LONGLONG timestamp=-1;
    const HRESULT result=display->GetCurrentImage(&hdr,&raw,&length,&timestamp);
    struct FreeDib { BYTE* p; ~FreeDib(){ if(p) CoTaskMemFree(p); } } dib{raw};
    // Before the first image the renderer is allowed not to have a frame yet.
    if (FAILED(result)) return false;
    require(raw && timestamp>=0 && timestamp<=kSecond && hdr.biWidth>0 && hdr.biWidth<=768 &&
            hdr.biHeight!=0 && hdr.biHeight>=-512 && hdr.biHeight<=512 &&
            (hdr.biBitCount==24||hdr.biBitCount==32),"RENDERER_IMAGE_FORMAT_UNEXPECTED");
    const auto rows=static_cast<DWORD>(hdr.biHeight<0?-hdr.biHeight:hdr.biHeight);
    const auto cols=static_cast<DWORD>(hdr.biWidth);
    const auto bpp=static_cast<DWORD>(hdr.biBitCount/8);
    const DWORD stride=(cols*bpp+3u)&~3u;
    require(length>=stride*rows && length<=2u*1024u*1024u,"RENDERER_IMAGE_BYTES_UNEXPECTED");
    BYTE low=255,high=0; std::uint64_t digest=1469598103934665603ULL;
    for (DWORD y=0;y<rows;++y) {
        for (DWORD x=0;x<cols;++x) {
            for (DWORD c=0;c<3;++c) {
                BYTE value=raw[y*stride+x*bpp+c];
                low=std::min(low,value); high=std::max(high,value);
                digest=(digest^value)*1099511628211ULL;
            }
        }
    }
    if (high-low<=16) return false;  // Black/blank image is not proof.
    LONGLONG clockTime{};
    if (FAILED(clock->GetTime(&clockTime))) return false;
    // For this exact 1s, 10fps fixture, the captured displayed sample must be
    // close to the independently queried common presentation clock.
    if (clockTime<0||clockTime>2*kSecond||
        clockTime-timestamp>3500000||timestamp-clockTime>3500000) return false;
    frame={timestamp,clockTime,digest};
    return true;
}

void proveRenderedSilentChart() {
    ComLifetime com; MfLifetime mf;
    FixedSystemModule mp4(L"mfmp4srcsnk.dll"), h264(L"msmpeg2vdec.dll");
    auto handler=mp4.create<IMFByteStreamHandler>(kMp4Handler);
    // No filename, URL, private input, or file read. Exact synthetic bytes only.
    auto admitted=std::make_shared<const Bytes>(std::begin(kEmbeddedSilentChart),std::end(kEmbeddedSilentChart));
    ComPtr<IStream> memory;
    memory.Attach(new ReadOnlyMemory(admitted));
    admitted.reset();
    ULONG changed=99; BYTE dummy{};
    require(memory->Write(&dummy,1,&changed)==STG_E_ACCESSDENIED && changed==0,"STREAM_WRITE_NOT_REJECTED");
    ComPtr<IMFByteStream> stream;
    hr(MFCreateMFByteStreamOnStream(memory.Get(),stream.GetAddressOf()),"MF_READONLY_STREAM_WRAPPER_FAILED");
    DWORD caps{}; QWORD length{};
    hr(stream->GetCapabilities(&caps),"MF_STREAM_CAPABILITIES_FAILED");
    hr(stream->GetLength(&length),"MF_STREAM_LENGTH_FAILED");
    require((caps&MFBYTESTREAM_IS_READABLE)&&(caps&MFBYTESTREAM_IS_SEEKABLE)&&
            !(caps&MFBYTESTREAM_IS_REMOTE)&&!(caps&MFBYTESTREAM_IS_WRITABLE)&&length==kFixtureBytes,
            "FIXED_EMBEDDED_STREAM_NOT_READONLY_LOCAL");
    OwnDisplayWindow window;
    SessionResources owned;
    owned.source=openSource(handler.Get(),stream.Get());
    ComPtr<IMFPresentationDescriptor> pd;
    hr(owned.source->CreatePresentationDescriptor(pd.GetAddressOf()),"MP4_PRESENTATION_DESCRIPTOR_FAILED");
    DWORD tracks{};
    hr(pd->GetStreamDescriptorCount(&tracks),"MP4_TRACK_COUNT_FAILED");
    require(tracks==1,"SILENT_CHART_TRACK_COUNT_CHANGED");
    BOOL selected=FALSE;
    ComPtr<IMFStreamDescriptor> sd;
    hr(pd->GetStreamDescriptorByIndex(0,&selected,sd.GetAddressOf()),"MP4_VIDEO_STREAM_DESCRIPTOR_FAILED");
    if (!selected) hr(pd->SelectStream(0),"MP4_VIDEO_SELECT_FAILED");
    ComPtr<IMFMediaTypeHandler> typeHandler;
    hr(sd->GetMediaTypeHandler(typeHandler.GetAddressOf()),"MP4_VIDEO_TYPE_HANDLER_FAILED");
    ComPtr<IMFMediaType> compressed;
    hr(typeHandler->GetCurrentMediaType(compressed.GetAddressOf()),"MP4_COMPRESSED_CURRENT_TYPE_FAILED");
    GUID major{}, subtype{}; UINT32 width{},height{},rateN{},rateD{};
    hr(compressed->GetGUID(MF_MT_MAJOR_TYPE,&major),"MP4_COMPRESSED_MAJOR_TYPE_FAILED");
    hr(compressed->GetGUID(MF_MT_SUBTYPE,&subtype),"MP4_COMPRESSED_SUBTYPE_FAILED");
    hr(MFGetAttributeSize(compressed.Get(),MF_MT_FRAME_SIZE,&width,&height),"MP4_COMPRESSED_GEOMETRY_FAILED");
    hr(MFGetAttributeRatio(compressed.Get(),MF_MT_FRAME_RATE,&rateN,&rateD),"MP4_COMPRESSED_FRAME_RATE_FAILED");
    require(major==MFMediaType_Video&&subtype==MFVideoFormat_H264&&width==96&&height==64&&
            rateD!=0&&static_cast<std::uint64_t>(rateN)==10ull*rateD,"UNEXPECTED_COMPRESSED_VIDEO_TYPE");
    auto decoder=h264.create<IMFTransform>(kH264Decoder);
    hr(decoder->SetInputType(0,compressed.Get(),0),"FIXED_H264_INPUT_TYPE_FAILED");
    selectNv12(decoder.Get());
    ComPtr<IMFMediaType> rawType;
    hr(decoder->GetOutputCurrentType(0,rawType.GetAddressOf()),"FIXED_H264_OUTPUT_TYPE_FAILED");
    // The actual synthetic chart is known 96x64, progressive, square pixels, 10fps.
    hr(MFSetAttributeRatio(rawType.Get(),MF_MT_FRAME_RATE,10,1),"FIXED_NV12_FRAME_RATE_FAILED");
    hr(MFSetAttributeRatio(rawType.Get(),MF_MT_PIXEL_ASPECT_RATIO,1,1),"FIXED_NV12_ASPECT_FAILED");
    hr(rawType->SetUINT32(MF_MT_INTERLACE_MODE,MFVideoInterlace_Progressive),"FIXED_NV12_PROGRESSIVE_FAILED");
    hr(decoder->SetOutputType(0,rawType.Get(),0),"FIXED_NV12_EXACT_TYPE_FAILED");

    // Fixed system renderer factory and the bound real stream sink. No topology
    // loader/resolver and no MFT auto-enumeration.
    hr(MFCreateVideoRendererActivate(window.hwnd,owned.activate.GetAddressOf()),"FIXED_EVR_FACTORY_FAILED");
    hr(owned.activate->ActivateObject(IID_PPV_ARGS(owned.sink.GetAddressOf())),"FIXED_EVR_ACTIVATE_FAILED");
    DWORD sinks{};
    hr(owned.sink->GetStreamSinkCount(&sinks),"EVR_STREAM_SINK_COUNT_FAILED");
    require(sinks==1,"UNEXPECTED_EVR_STREAM_SINK_COUNT");
    ComPtr<IMFStreamSink> streamSink;
    hr(owned.sink->GetStreamSinkByIndex(0,streamSink.GetAddressOf()),"EVR_STREAM_SINK_FAILED");
    DWORD sinkId{};
    hr(streamSink->GetIdentifier(&sinkId),"EVR_STREAM_SINK_ID_FAILED");
    ComPtr<IMFMediaTypeHandler> sinkType;
    hr(streamSink->GetMediaTypeHandler(sinkType.GetAddressOf()),"EVR_TYPE_HANDLER_FAILED");
    hr(sinkType->IsMediaTypeSupported(rawType.Get(),nullptr),"EVR_FIXED_NV12_NOT_SUPPORTED");
    hr(sinkType->SetCurrentMediaType(rawType.Get()),"EVR_FIXED_NV12_TYPE_FAILED");

    ComPtr<IMFTopology> topology;
    hr(MFCreateTopology(topology.GetAddressOf()),"EXPLICIT_TOPOLOGY_CREATE_FAILED");
    // No hardware transform or DXVA manager requested. The presentation itself
    // may use the Windows desktop graphics renderer, not a generation GPU job.
    hr(topology->SetUINT32(MF_TOPOLOGY_HARDWARE_MODE,MFTOPOLOGY_HWMODE_SOFTWARE_ONLY),"TOPOLOGY_SOFTWARE_ONLY_FAILED");
    hr(topology->SetUINT32(MF_TOPOLOGY_DXVA_MODE,MFTOPOLOGY_DXVA_NONE),"TOPOLOGY_DXVA_DISABLED_FAILED");
    auto src=makeNode(MF_TOPOLOGY_SOURCESTREAM_NODE);
    auto dec=makeNode(MF_TOPOLOGY_TRANSFORM_NODE);
    auto dst=makeNode(MF_TOPOLOGY_OUTPUT_NODE);
    hr(src->SetUnknown(MF_TOPONODE_SOURCE,owned.source.Get()),"SOURCE_NODE_SOURCE_FAILED");
    hr(src->SetUnknown(MF_TOPONODE_PRESENTATION_DESCRIPTOR,pd.Get()),"SOURCE_NODE_PD_FAILED");
    hr(src->SetUnknown(MF_TOPONODE_STREAM_DESCRIPTOR,sd.Get()),"SOURCE_NODE_SD_FAILED");
    hr(src->SetOutputPrefType(0,compressed.Get()),"SOURCE_NODE_NATIVE_TYPE_FAILED");
    hr(dec->SetObject(decoder.Get()),"DECODER_NODE_FIXED_OBJECT_FAILED");
    hr(dec->SetInputPrefType(0,compressed.Get()),"DECODER_NODE_INPUT_TYPE_FAILED");
    hr(dec->SetOutputPrefType(0,rawType.Get()),"DECODER_NODE_OUTPUT_TYPE_FAILED");
    hr(dst->SetObject(streamSink.Get()),"OUTPUT_NODE_BOUND_STREAM_SINK_FAILED");
    hr(dst->SetUINT32(MF_TOPONODE_STREAMID,sinkId),"OUTPUT_NODE_EXACT_STREAM_ID_FAILED");
    hr(dst->SetUINT32(MF_TOPONODE_NOSHUTDOWN_ON_REMOVE,FALSE),"OUTPUT_NODE_SHUTDOWN_REQUIRED");
    hr(dst->SetInputPrefType(0,rawType.Get()),"OUTPUT_NODE_EXACT_TYPE_FAILED");
    hr(topology->AddNode(src.Get()),"TOPOLOGY_ADD_SOURCE_FAILED");
    hr(topology->AddNode(dec.Get()),"TOPOLOGY_ADD_DECODER_FAILED");
    hr(topology->AddNode(dst.Get()),"TOPOLOGY_ADD_SINK_FAILED");
    hr(src->ConnectOutput(0,dec.Get(),0),"TOPOLOGY_DIRECT_SOURCE_LINK_FAILED");
    hr(dec->ConnectOutput(0,dst.Get(),0),"TOPOLOGY_DIRECT_SINK_LINK_FAILED");
    hr(MFCreateMediaSession(nullptr,owned.session.GetAddressOf()),"MF_MEDIA_SESSION_CREATE_FAILED");
    hr(owned.session->SetTopology(MFSESSION_SETTOPOLOGY_NORESOLUTION,topology.Get()),"MF_SET_FULL_TOPOLOGY_FAILED");
    bool ready=false;
    const auto readyDeadline=GetTickCount64()+kObserveMs;
    while (GetTickCount64()<readyDeadline&&!ready) {
        pumpOwnWindow();
        MediaEventData data{};
        while(pollSessionEvent(owned.session.Get(),data)) {
            if(data.type==MESessionTopologyStatus) {
                UINT32 status{};
                hr(data.event->GetUINT32(MF_EVENT_TOPOLOGY_STATUS,&status),"TOPOLOGY_STATUS_MISSING");
                if(status==MF_TOPOSTATUS_READY) { ready=true; break; }
            }
        }
        if(!ready) Sleep(10);
    }
    require(ready,"FULL_TOPOLOGY_READY_TIMEOUT");
    validateFullTopology(owned.session.Get(),topology.Get(),src.Get(),dec.Get(),dst.Get(),
                         owned.source.Get(),decoder.Get(),streamSink.Get());
    ComPtr<IMFVideoDisplayControl> display;
    hr(MFGetService(owned.sink.Get(),MR_VIDEO_RENDER_SERVICE,IID_PPV_ARGS(display.GetAddressOf())),
       "OWN_EVR_DISPLAY_CONTROL_FAILED");
    RECT client{};
    require(GetClientRect(window.hwnd,&client)!=FALSE,"OWN_EVR_CLIENT_RECT_FAILED");
    hr(display->SetVideoPosition(nullptr,&client),"OWN_EVR_POSITION_FAILED");
    ComPtr<IMFClock> baseClock;
    hr(owned.session->GetClock(baseClock.GetAddressOf()),"MEDIA_SESSION_CLOCK_FAILED");
    ComPtr<IMFPresentationClock> presentationClock;
    hr(baseClock.As(&presentationClock),"MEDIA_SESSION_PRESENTATION_CLOCK_FAILED");
    PROPVARIANT start{}; start.vt=VT_I8; start.hVal.QuadPart=0;
    hr(owned.session->Start(&GUID_NULL,&start),"REAL_SESSION_START_FAILED");
    bool started=false,ended=false; std::vector<RenderFrame> observed;
    const auto finishDeadline=GetTickCount64()+kObserveMs;
    while(GetTickCount64()<finishDeadline&&!ended) {
        pumpOwnWindow();
        MediaEventData data{};
        while(pollSessionEvent(owned.session.Get(),data)) {
            if(data.type==MESessionStarted) started=true;
            if(data.type==MESessionEnded) ended=true;
        }
        if(started&&observed.size()<2) {
            RenderFrame f{};
            if(currentRenderedFrame(display.Get(),presentationClock.Get(),f)&&
               (observed.empty()||(f.time>observed.back().time&&f.clock>observed.back().clock&&
                                   f.digest!=observed.back().digest))) observed.push_back(f);
        }
        if(!ended) Sleep(25);
    }
    require(started&&ended,"REAL_SESSION_START_OR_END_NOT_OBSERVED");
    require(observed.size()==2,"TWO_REAL_MOVING_EVR_IMAGES_AND_CLOCK_NOT_PROVEN");
    // Before reporting success, close and shut down only this session/source/sink.
    display.Reset(); presentationClock.Reset(); baseClock.Reset();
    owned.closeChecked();
    std::cout<<"R6_FIXED_DIRECT_SESSION_SILENT_RENDER=PASS; REAL_EVR_IMAGES=2; "
                "RENDER_PTS_INCREASING=PASS; SESSION_CLOCK_INCREASING=PASS; "
                "FULL_TOPOLOGY_EXACT_THREE_NODES=PASS; SESSION_STARTED_AND_ENDED=PASS; "
                "SESSION_CLOSE_SHUTDOWN=PASS; MF_LITE=TRUE; NULL_URL=TRUE; AUDIO=UNVERIFIED; "
                "OWN_SYNTHETIC_WINDOW_ONLY; NOT_PRODUCT\n";
    std::cout<<"R6_RENDER_PROOF_PTS_100NS="<<observed[0].time<<","<<observed[1].time
             <<"; CLOCK_100NS="<<observed[0].clock<<","<<observed[1].clock<<"\n";
}
}
int wmain(int argc,wchar_t**) {
    try {
        require(argc==1,"R6_DISPLAY_DIAGNOSTIC_ACCEPTS_NO_ARGUMENTS");
        require(SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)!=FALSE,"SYSTEM_DLL_SEARCH_RESTRICTION_FAILED");
        proveRenderedSilentChart();
        return 0;
    } catch(const std::exception& error) {
        std::cerr<<"R6_FIXED_DISPLAY_FEASIBILITY_FAILED: "<<error.what()<<"\n";
        return 2;
    }
}
