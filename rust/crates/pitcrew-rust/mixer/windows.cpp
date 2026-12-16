#define NOMINMAX
#include "duck.h"
#include <windows.h>
#include <mmdeviceapi.h>
#include <audiopolicy.h>
#include <wrl/client.h>
#include <string>
#include <algorithm>
using Microsoft::WRL::ComPtr;
namespace {
std::string utf8(const wchar_t*value){if(!value)return {};
    int n=WideCharToMultiByte(CP_UTF8,0,value,-1,nullptr,0,nullptr,nullptr);if(n<=1)return {};
    std::string s(n,'\0');WideCharToMultiByte(CP_UTF8,0,value,-1,s.data(),n,nullptr,nullptr);s.pop_back();return s;
}
bool visit(Decide fn,void *data){
    ComPtr<IMMDeviceEnumerator> e;
    if(FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator),nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&e))))return false;
    ComPtr<IMMDeviceCollection> devices;if(FAILED(e->EnumAudioEndpoints(eRender,DEVICE_STATE_ACTIVE,&devices)))return false;
    UINT count=0;if(FAILED(devices->GetCount(&count)))return false;
    bool okay=true;
    for(UINT i=0;i<count;i++){
        ComPtr<IMMDevice>d;ComPtr<IAudioSessionManager2>manager;ComPtr<IAudioSessionEnumerator>sessions;
        if(FAILED(devices->Item(i,&d))||FAILED(d->Activate(__uuidof(IAudioSessionManager2),CLSCTX_INPROC_SERVER,nullptr,reinterpret_cast<void**>(manager.GetAddressOf())))||
            FAILED(manager->GetSessionEnumerator(&sessions)))continue;
        int n=0;if(FAILED(sessions->GetCount(&n)))continue;
        for(int j=0;j<n;j++){
            ComPtr<IAudioSessionControl>base;ComPtr<IAudioSessionControl2>control;ComPtr<ISimpleAudioVolume> vol;
            if(FAILED(sessions->GetSession(j,&base))||FAILED(base.As(&control))||FAILED(base.As(&vol)))continue;
            DWORD pid=0;if(FAILED(control->GetProcessId(&pid))||!pid||pid==GetCurrentProcessId())continue;
            HANDLE process=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);if(!process)continue;
            wchar_t name[32768];DWORD size=32768;bool read=QueryFullProcessImageNameW(process,0,name,&size)!=0;CloseHandle(process);if(!read)continue;
            LPWSTR instance=nullptr;if(FAILED(control->GetSessionInstanceIdentifier(&instance)))continue;
            auto id=utf8(instance);CoTaskMemFree(instance);auto process_name=utf8(name);
            float current=0,target=0;if(!id.empty() && SUCCEEDED(vol->GetMasterVolume(&current)) && fn(data,id.c_str(),process_name.c_str(),pid,&current,1,&target)){
                if(FAILED(vol->SetMasterVolume(std::clamp(target,0.f,1.f),nullptr)))okay=false;
            }
        }
    }
    return okay;
}
}
extern "C" int pitcrew_mix_sessions(Decide fn,void*data){
    HRESULT init=CoInitializeEx(nullptr,COINIT_MULTITHREADED);if(FAILED(init))return 0;
    bool ok=false;try{ok=visit(fn,data);}catch(...){}CoUninitialize();return ok?1:0;
}
