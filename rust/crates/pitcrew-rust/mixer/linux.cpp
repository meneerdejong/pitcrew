#include "duck.h"
#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstring>
#include <cstdlib>
#include <dlfcn.h>
#include <string>
#include <thread>
#include <vector>

// The stable x86-64 libpulse sink-input ABI used by PitCrew.Services/PulseMixer.cs.
// Load libpulse at runtime so an installation without desktop audio can still start.
namespace {
using SinkCallback=void (*)(void*,const void*,int,void*);
struct Volume{uint8_t channels;uint8_t pad[3];uint32_t values[32];};
struct Api {
    void *lib=nullptr;
    void *(*loop_new)()=nullptr;void(*loop_free)(void*)=nullptr;void*(*loop_api)(void*)=nullptr;
    int(*iterate)(void*,int,int*)=nullptr;
    void *(*context_new)(void*,const char*)=nullptr;int(*connect)(void*,const char*,int,const void*)=nullptr;
    int(*state)(const void*)=nullptr;void(*disconnect)(void*)=nullptr;void(*unref)(void*)=nullptr;
    void *(*list)(void*,SinkCallback,void*)=nullptr;void *(*set)(void*,uint32_t,const Volume*,void(*)(void*,int,void*),void*)=nullptr;
    const char *(*gets)(const void*,const char*)=nullptr;
    void(*operation_unref)(void*)=nullptr;void(*operation_cancel)(void*)=nullptr;int(*operation_state)(const void*)=nullptr;
    double(*linear)(uint32_t)=nullptr;uint32_t(*volume)(double)=nullptr;
    template<class T>bool get(T &p,const char*name){p=reinterpret_cast<T>(dlsym(lib,name));return p!=nullptr;}
    bool open(){
        lib=dlopen("libpulse.so.0",RTLD_NOW|RTLD_LOCAL);return lib&&
        get(loop_new,"pa_mainloop_new")&&get(loop_free,"pa_mainloop_free")&&get(loop_api,"pa_mainloop_get_api")&&
        get(iterate,"pa_mainloop_iterate")&&get(context_new,"pa_context_new")&&get(connect,"pa_context_connect")&&
        get(state,"pa_context_get_state")&&get(disconnect,"pa_context_disconnect")&&get(unref,"pa_context_unref")&&
        get(list,"pa_context_get_sink_input_info_list")&&get(set,"pa_context_set_sink_input_volume")&&get(gets,"pa_proplist_gets")&&
        get(operation_unref,"pa_operation_unref")&&get(operation_cancel,"pa_operation_cancel")&&get(operation_state,"pa_operation_get_state")&&
        get(linear,"pa_sw_volume_to_linear")&&get(volume,"pa_sw_volume_from_linear");
    }
    ~Api(){if(lib)dlclose(lib);}
};
struct Mixer {
    Api api;void *loop=nullptr,*ctx=nullptr;
    Decide decide=nullptr;void *user=nullptr;bool okay=true;
    std::vector<std::pair<uint32_t,Volume>> writes;
    ~Mixer(){if(ctx){api.disconnect(ctx);api.unref(ctx);}if(loop)api.loop_free(loop);}
    template<class F>bool wait(F done){
        const auto limit=std::chrono::steady_clock::now()+std::chrono::milliseconds(750);
        while(!done()){if(api.state(ctx)>=5||std::chrono::steady_clock::now()>=limit||api.iterate(loop,0,nullptr)<0)return false;std::this_thread::sleep_for(std::chrono::milliseconds(2));}return true;
    }
    bool operation(void*op){if(!op)return false;
        bool done=wait([&]{return api.operation_state(op)!=0;});if(!done)api.operation_cancel(op);api.operation_unref(op);return done;}
    bool init(){return api.open()&&(loop=api.loop_new())&&(ctx=api.context_new(api.loop_api(loop),"PitCrew game mixer"))&&
        api.connect(ctx,nullptr,1,nullptr)>=0&&wait([&]{return api.state(ctx)==4;});}
    static void item(void*,const void*info,int end,void*data){
        auto &m=*static_cast<Mixer*>(data);if(end<0){m.okay=false;return;}if(end||!info)return;
        auto raw=static_cast<const uint8_t*>(info);uint32_t index;Volume v{};const void*props=nullptr;
        std::memcpy(&index,raw,4);std::memcpy(&v,raw+172,sizeof(v));std::memcpy(&props,raw+344,sizeof(props));
        if(!props||v.channels==0||v.channels>32)return;
        const char*bin=m.api.gets(props,"application.process.binary");const char*pid=m.api.gets(props,"application.process.id");
        if(!pid)return;
        uint32_t owner=static_cast<uint32_t>(std::strtoul(pid,nullptr,10));if(!owner)return;
        float current[32]{},target[32]{};for(unsigned i=0;i<v.channels;i++)current[i]=static_cast<float>(m.api.linear(v.values[i]));
        auto id=std::to_string(owner)+":"+std::to_string(index);
        if(m.decide(m.user,id.c_str(),bin?bin:"",owner,current,v.channels,target)){
            for(unsigned i=0;i<v.channels;i++){v.values[i]=m.api.volume(std::max(0.f,target[i]));}
            m.writes.emplace_back(index,v);
        }
    }
    static void complete(void*,int success,void*data){if(!success)static_cast<Mixer*>(data)->okay=false;}
    bool run(Decide fn,void*data){decide=fn;user=data;
        if(!init() || !operation(api.list(ctx,item,this)))return false;
        for(auto &entry:writes){if(!operation(api.set(ctx,entry.first,&entry.second,complete,this)))okay=false;}
        return okay;
    }
};
}
extern "C" int pitcrew_mix_sessions(Decide fn,void*data){if(sizeof(void*)!=8)return 0;try{Mixer m;return m.run(fn,data)?1:0;}catch(...){return 0;}}
