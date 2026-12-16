#define NOMINMAX
#include <windows.h>
#include <mmsystem.h>
#include <algorithm>
#include <string>
#include <cwctype>
#include <cstring>

// The driver must choose one numbered WinMM slot in the UI. Never enumerate slots,
// use DirectInput/HID device paths, or try a different slot when this one disappears.
namespace {
std::wstring reg_value(HKEY root,const std::wstring &key,const std::wstring &value) {
    wchar_t buffer[256]{}; DWORD size=sizeof(buffer);
    return RegGetValueW(root,key.c_str(),value.c_str(),RRF_RT_REG_SZ,nullptr,buffer,&size)==ERROR_SUCCESS
        ?std::wstring(buffer):std::wstring{};
}
std::wstring product(unsigned slot, const JOYCAPSW&caps) {
    const std::wstring base=L"System\\CurrentControlSet\\Control\\MediaProperties\\PrivateProperties\\Joystick";
    const auto value=L"Joystick"+std::to_wstring(slot+1)+L"OEMName";
    for (const auto &sub:{base+L"\\"+caps.szRegKey+L"\\CurrentJoystickSettings",base+L"\\CurrentJoystickSettings"}) {
        for(HKEY root:{HKEY_CURRENT_USER,HKEY_LOCAL_MACHINE}) {
            auto id=reg_value(root,sub,value);if(id.empty()||id.find(L'\\')!=std::wstring::npos)continue;
            auto name=reg_value(HKEY_LOCAL_MACHINE,base+L"\\OEM\\"+id,L"OEMName");
            if(!name.empty())return name;
        }
    }
    return caps.szPname;
}
}
extern "C" int pitcrew_wheel_name(unsigned slot,char *output,unsigned size) {
    if(slot>=16||!output||size<2)return 0;
    JOYCAPSW caps{};
    if(joyGetDevCapsW(slot,&caps,sizeof(caps))!=JOYERR_NOERROR || !caps.wNumButtons)return 0;
    auto name=product(slot,caps);auto lower=name;
    std::transform(lower.begin(),lower.end(),lower.begin(),[](wchar_t c){return std::towlower(c);});
    if(lower.empty()||lower.find(L"vjoy")!=lower.npos||lower.find(L"virtual joystick")!=lower.npos||
        lower.find(L"pc-joystick")!=lower.npos||lower.find(L"unnamed")!=lower.npos)return 0;
    return WideCharToMultiByte(CP_UTF8,0,name.c_str(),-1,output,size,nullptr,nullptr)>0;
}
extern "C" int pitcrew_wheel_buttons(unsigned slot,const char *expected,unsigned *buttons) {
    if(!expected||!buttons)return 0;
    char name[1024]{};if(!pitcrew_wheel_name(slot,name,sizeof(name))||std::strcmp(expected,name)!=0)return 0;
    JOYINFOEX state{};state.dwSize=sizeof(state);state.dwFlags=JOY_RETURNBUTTONS;
    if(joyGetPosEx(slot,&state)!=JOYERR_NOERROR)return 0;
    *buttons=state.dwButtons;return 1;
}
