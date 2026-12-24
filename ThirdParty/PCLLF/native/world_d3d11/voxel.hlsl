// SPDX-License-Identifier: MPL-2.0
// Same 8^3 brick layout, sprite mip levels and face orientation as the CPU tracer.
cbuffer Camera : register(b0) {
    float4 EyeNear,ForwardFootprint,RightWidth,UpHeight;
    int4 LowerTop,UpperFlags;
    int4 Grid;
    int4 Origin;
    int4 Horizon;
    int4 Options;
};
StructuredBuffer<uint> Directory : register(t0);
StructuredBuffer<uint> Cells : register(t1);
StructuredBuffer<uint> Materials : register(t2);
StructuredBuffer<uint> Textures : register(t3);
StructuredBuffer<uint> Faces : register(t4);
StructuredBuffer<uint> Ground : register(t5);
StructuredBuffer<uint> Elevation : register(t6);
StructuredBuffer<uint> Biomes : register(t7);

float4 vs(uint id:SV_VertexID):SV_Position {
    return float4(float2((id<<1)&2,id&2)*float2(2,-2)+float2(-1,1),0,1);
}
float4 unpackPixel(uint v) {
    return float4((v>>16)&255,(v>>8)&255,v&255,v>>24)/255.0;
}
bool inside(int3 p) {
    return all(p>=LowerTop.xyz) && all(p<=UpperFlags.xyz) && p.y<=LowerTop.w;
}
uint stateAt(int3 p,out int jump) {
    int3 b=(p>>3)-(LowerTop.xyz>>3);
    uint address=Directory[(b.y*Grid.y+b.z)*Grid.x+b.x];
    jump=address==0 ? 8:1;
    if(address==0 || (address&0x80000000)!=0) return address&65535;
    uint offset=((p.y&7)<<6)|((p.z&7)<<3)|(p.x&7);
    uint pair=Cells[address-1+(offset>>1)];
    return (pair>>((offset&1)*16))&65535;
}
bool opaque(int3 p) {
    if(!inside(p)) return false;
    int jump;
    uint id=stateAt(p,jump);
    return id!=0 && (Materials[id*6+3]&1)!=0;
}
float illumination(int3 p) {
    if(Grid.w==0 || !inside(p)) return 1;
    int3 section=(p>>4)-(LowerTop.xyz>>4);
    int address=asint(Directory[Grid.w+(section.y*(Grid.y>>1)+section.z)*(Grid.x>>1)+section.x]);
    if(address==0) return 1;
    int level=-1-address;
    if(address>0) {
        int i=((p.y&15)<<8)|((p.z&15)<<4)|(p.x&15);
        level=(Cells[address-1+(i>>3)]>>((i&7)*4))&15;
    }
    return .22+.052*level;
}
float neighbourLight(int3 p) {return opaque(p) ? -1 : illumination(p);}
float corner(float center,float a,float b,float diagonal) {
    if(a<0 && b<0) return center*.4;
    float blocked=(a<0?1:0)+(b<0?1:0)+(diagonal<0?1:0);
    return (center+max(0,a)+max(0,b)+max(0,diagonal))*(1-.2*blocked)/(4-blocked);
}
float ambient(int3 cell,int face,int slope,float3 coord) {
    int3 tangent=face==0 ? int3(0,0,1) : int3(1,0,0);
    int3 bitangent=face==1 ? int3(0,0,1) : int3(0,1,0);
    int3 n=int3(face==0,face==1,face==2);
    int3 p=cell+n*slope;
    if(p.y>LowerTop.w) return 1;
    float center=illumination(p);
    float a=neighbourLight(p-tangent),b=neighbourLight(p+tangent),c=neighbourLight(p-bitangent),d=neighbourLight(p+bitangent);
    float2 uv=float2(face==0 ? coord.z : coord.x,face==1 ? coord.z : coord.y);
    return lerp(lerp(corner(center,a,c,neighbourLight(p-tangent-bitangent)),corner(center,b,c,neighbourLight(p+tangent-bitangent)),uv.x),
        lerp(corner(center,a,d,neighbourLight(p-tangent+bitangent)),corner(center,b,d,neighbourLight(p+tangent+bitangent)),uv.x),uv.y);
}
static const float3 Sun = float3(.45,.82,.35);
bool shadow(int3 p,float3 uvw) {
    float3 inv=1.0/Sun;
    float3 dt=(1-uvw)*inv;
    [loop] for(int i=0;i<20;i++) {
        bool3 first=dt<=min(dt.yzx,dt.zxy);
        int3 step=int3(first.x,!first.x&&first.y,!first.x&&!first.y);
        p+=step;dt+=step*inv;
        if(!inside(p)) break;
        if(opaque(p)) return true;
    }
    return false;
}
float4 sprite(uint id,float2 uv,int mip) {
    uint size=16>>mip;
    uint2 ij=min((uint2)(saturate(uv)*size),size-1);
    uint begin=(1024-4*size*size)/3;
    return unpackPixel(Textures[id*341+begin+ij.y*size+ij.x]);
}
float3 face3(uint i) {return asfloat(uint3(Faces[i],Faces[i+1],Faces[i+2]));}
float2 face2(uint i) {return asfloat(uint2(Faces[i],Faces[i+1]));}
float4 model(uint begin,uint count,inout float3 coord,float3 dir,float distance,int mip,out float light,out bool facesSun,out bool tintFace) {
    tintFace=false;
    facesSun=false;
    float4 best=0;
    float limit=distance+.0005;
    light=1;
    [loop] for(uint k=0;k<count;k++) {
        uint i=(begin+k)*20;
        float3 normal=face3(i+3);
        float det=dot(dir,normal);
        if(abs(det)<1e-9) continue;
        float3 delta=coord-face3(i);
        float t=-dot(normal,delta)/det;
        if(t<-.0005 || t>=limit) continue;
        float3 local=delta+dir*t;
        float u=dot(local,face3(i+6)),v=dot(local,face3(i+9));
        if(u<-.0001 || v<-.0001 || u+v>1.0001) continue;
        float2 uv=face2(i+12)+u*face2(i+14)+v*face2(i+16);
        uint textureId=Faces[i+19];
        float4 value=sprite(textureId&65535,uv,mip);
        if(value.a<=0) continue;
        light=asfloat(Faces[i+18]);best=value;limit=t;
        tintFace=(textureId&65536)!=0;
        facesSun=dot(det<0 ? normal : -normal,Sun)>0;
    }
    if(best.a>0) coord+=limit*dir;
    return best;
}
float4 terrain(float2 xz,out int y) {
    int2 ij=((int2(floor(xz))+Origin.xy)>>Options.x)-Horizon.xy;
    y=-32768;
    if(any(ij<0) || any(ij>=Horizon.zw)) return 0;
    int i=ij.y*Horizon.z+ij.x;
    y=asint(Elevation[i]);
    return unpackPixel(Ground[i]);
}
float4 sky(float3 eye,float3 direction) {
    if(Horizon.z==0 || direction.y>=-.001) return 0;
    float t=(Origin.z-eye.y)/direction.y;
    if(t<0) return 0;
    float2 p=eye.xz+t*direction.xz;
    int y;
    float4 result=terrain(p,y);
    if(y!=-32768) {
        float s=(min(y,LowerTop.w)+1-eye.y)/direction.y;
        float4 alt=terrain(eye.xz+s*direction.xz,y);
        if(alt.a>0) result=alt;
    }
    float fog=clamp((max(abs(p.x),abs(p.y))-Origin.w*.7)/600,.02,.28);
    result.rgb=lerp(result.rgb,float3(174,200,220)*(result.a/255.0),fog);
    return result;
}
float4 ps(float4 pos:SV_Position):SV_Target {
    float2 ndc=pos.xy/float2(RightWidth.w,UpHeight.w)*float2(2,-2)+float2(-1,1);
    float3 offset=ndc.x*RightWidth.xyz+ndc.y*UpHeight.xyz;
    bool ortho=(UpperFlags.w&1)!=0;
    float3 eye=EyeNear.xyz+(ortho ? offset : 0);
    float3 dir=ForwardFootprint.xyz+(ortho ? 0 : offset);
    dir+=float3(abs(dir.x)<1e-9,abs(dir.y)<1e-9,abs(dir.z)<1e-9)*1e-9;
    float3 inv=1/dir;
    int3 high=UpperFlags.xyz;
    high.y=min(high.y,LowerTop.w);
    float3 t0=(LowerTop.xyz-eye)*inv,t1=(high+1-eye)*inv;
    float3 a=min(t0,t1),b=max(t0,t1);
    float t=max(max(a.x,a.y),max(a.z,EyeNear.w));
    float end=min(min(b.x,b.y),b.z);
    int face=a.x>=a.y && a.x>=a.z ? 0 : a.y>=a.z ? 1:2;
    float4 result=0;
    float haze=1;
    bool inWater=false;
    [loop] for(int k=0;k<3072 && t<end;k++) {
        float bias=max(.00002,abs(t)*2.5e-7);
        float3 p=eye+dir*(t+bias);
        int3 cell=int3(floor(p));
        if(!inside(cell)) break;
        int jump;
        uint id=stateAt(cell,jump);
        float3 dt=((cell & -jump)+int3(dir>0)*jump-eye)*inv;
        float next=min(dt.x,min(dt.y,dt.z));
        if(id==0) inWater=false;
        else {
            uint mat=id*6;
            uint flags=Materials[mat+3];
            uint tint=(flags>>2)&3;
            bool water=tint==3;
            int slope=dir[face]>0 ? -1 : 1;
            int mip=firstbithigh((uint)clamp(ForwardFootprint.w*(ortho ? 1 : t),1,16));
            float light;
            float3 coord=p-cell;
            uint count=Materials[mat+5];
            float4 value;
            // Sun is in the positive octant. Never trace through a back-facing cube.
            bool facesSun=slope>0;
            bool tintFace=(flags&16)==0 || (face==1 && slope>0);
            float2 uv=0;
            if(count==0) {
                if(face==0) {uv=float2(slope<0?coord.z:1-coord.z,1-coord.y);light=.78;}
                else if(face==1) {uv=float2(coord.x,slope>0?coord.z:1-coord.z);light=slope>0?1:.68;}
                else {uv=float2(slope>0?coord.x:1-coord.x,1-coord.y);light=.88;}
                value=sprite(Materials[mat+(face==1?(slope>0?0:1):2)],uv,mip);
            } else value=model(Materials[mat+4],count,coord,dir,next-t,mip,light,facesSun,tintFace);
            if(value.a>0) {
                if(result.a==0) {
                    float edge=max(abs(p.x-8),abs(p.z-8))-(Origin.w+8);
                    haze=Horizon.z==0 ? 0 : edge>-.001 ? 1 : clamp((edge+24)/24,0,.98);
                }
                if(water) value.a=clamp(1-exp(-.145*max(0,min(next,end)-t)*length(dir))*(inWater ? 1 : .68),.004,.99);
                uint overlay=face!=1 ? flags>>8 : 0;
                if(tint!=0 && (tintFace || water || overlay!=0)) {
                    uint base=Grid.z==0 ? (water?0x4075c8:(tint==2?0x589338:0x86b75b)):
                        Biomes[(((cell.z-LowerTop.z)>>2)*Grid.z+((cell.x-LowerTop.x)>>2))*3+tint-1];
                    float4 layer=overlay!=0 ? sprite(overlay-1,uv,mip) : value;
                    float3 tinted=saturate(unpackPixel(base).rgb*clamp(.281+max(layer.r,max(layer.g,layer.b)),.39,1.11));
                    value.rgb=lerp(value.rgb,tinted,overlay!=0 ? layer.a : 1);
                }
                if((flags&2)!=0) light=1;
                else {
                    if((UpperFlags.w&2)!=0) light*=!water && count==0 ? ambient(cell,face,slope,coord) : illumination(cell);
                    if((UpperFlags.w&4)!=0 && !water && facesSun) {
                        if(count==0) coord=max(coord,float3(face==0,face==1,face==2));
                        if(shadow(cell,coord)) light*=.68;
                    }
                }
                if((UpperFlags.w&8)!=0 && face==1 && slope>0 && cell.y==LowerTop.w && cell.y<UpperFlags.y &&
                    any(abs(coord.xz-.5)>.445)) {
                    int jumpAbove;
                    if(stateAt(cell+int3(0,1,0),jumpAbove)!=0) light*=1.27;
                }
                float weight=(1-result.a)*value.a;
                result+=float4(saturate(value.rgb*light),1)*weight;
                if(result.a>.995) break;
            }
            inWater=water;
        }
        face=dt.x<=dt.y && dt.x<=dt.z ? 0 : dt.y<=dt.z ? 1:2;
        t=next>t ? next : t+bias;
    }
    if(haze>0) {
        float4 distant=sky(eye,dir);
        if(haze>=1) return distant;
        if(distant.a!=0) result=lerp(result,distant,haze);
    }
    return result;
}
