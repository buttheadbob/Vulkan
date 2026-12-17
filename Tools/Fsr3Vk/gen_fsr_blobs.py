import os, re, subprocess, struct, sys, shutil
root = sys.argv[1] if len(sys.argv) > 1 else os.environ.get('FFX_SDK_DIR', '')
outdir = sys.argv[2] if len(sys.argv) > 2 else os.environ.get('FSR3_GENERATED_DIR', 'generated')
gl = (sys.argv[3] if len(sys.argv) > 3 else os.environ.get('GLSLANG')) or shutil.which('glslangValidator') or ''
variant = sys.argv[4] if len(sys.argv) > 4 else 'fp32'
if variant not in ('fp32', 'fp16'):
    raise SystemExit('variant must be fp32 or fp16')
if not root or not os.path.isdir(root):
    raise SystemExit('FFX_SDK_DIR must point at an extracted FidelityFX SDK 1.1.4 tree')
if not gl or not os.path.exists(gl):
    raise SystemExit('glslangValidator not found (set GLSLANG)')
if not os.path.exists(f'{root}/sdk/src/backends/vk/shaders/fsr3upscaler'):
    raise SystemExit(f'not a FidelityFX SDK tree: {root}')
os.makedirs(outdir, exist_ok=True)
passes=[f[:-5] for f in sorted(os.listdir(root+'/sdk/src/backends/vk/shaders/fsr3upscaler')) if f.endswith('.glsl')]
defs=['-DFFX_GLSL=1','-DFFX_GPU=1','-DFFX_HALF=' + ('1' if variant == 'fp16' else '0'),
 '-DFFX_FSR3UPSCALER_OPTION_UPSAMPLE_SAMPLERS_USE_DATA_HALF=0',
 '-DFFX_FSR3UPSCALER_OPTION_ACCUMULATE_SAMPLERS_USE_DATA_HALF=0',
 '-DFFX_FSR3UPSCALER_OPTION_REPROJECT_SAMPLERS_USE_DATA_HALF=1',
 '-DFFX_FSR3UPSCALER_OPTION_POSTPROCESSLOCKSTATUS_SAMPLERS_USE_DATA_HALF=0',
 '-DFFX_FSR3UPSCALER_OPTION_UPSAMPLE_USE_LANCZOS_TYPE=2',
 # History reprojection kernel: 0 = reference Lanczos (sin), default since 2026-12-17 (deterministic 4K Quality pan:
 # 16 % less frame-to-frame residual than 2 = polynomial approximation at the same sharpness, +0.03 ms). The LUT
 # variant (1) blurred every reprojected history sample on Linux/RADV (2x2 block look).
 '-DFFX_FSR3UPSCALER_OPTION_REPROJECT_USE_LANCZOS_TYPE=' + os.environ.get('FSR3_REPROJECT_LANCZOS', '0'),
 '-DFFX_FSR3UPSCALER_OPTION_HDR_COLOR_INPUT=1',
 '-DFFX_FSR3UPSCALER_OPTION_LOW_RESOLUTION_MOTION_VECTORS=1',
 '-DFFX_FSR3UPSCALER_OPTION_JITTERED_MOTION_VECTORS=0',
 '-DFFX_FSR3UPSCALER_OPTION_INVERTED_DEPTH=1',
 '-DFFX_FSR3UPSCALER_OPTION_APPLY_SHARPENING=1']
header=[]
header.append('// Generated from the FidelityFX FSR3 shaders; MIT licensed.')
header.append('#pragma once')
header.append('#include <stdint.h>')
header.append('#include <FidelityFX/host/ffx_types.h>')
header.append('#include <FidelityFX/host/ffx_fsr3upscaler.h>')
header.append(f'namespace fsr3blobs_{variant} {{')
meta={}
variants=[]
for p in passes:
    if p == 'ffx_fsr3upscaler_accumulate_pass':
        variants.append((p, 'accumulate', '0', 'FFX_FSR3UPSCALER_PASS_ACCUMULATE'))
        variants.append((p, 'accumulate_sharpen', '1', 'FFX_FSR3UPSCALER_PASS_ACCUMULATE_SHARPEN'))
    else:
        en = 'FFX_FSR3UPSCALER_PASS_' + p.replace('ffx_fsr3upscaler_', '').replace('_pass', '').upper()
        if p == 'ffx_fsr3upscaler_autogen_reactive_pass':
            en = 'FFX_FSR3UPSCALER_PASS_GENERATE_REACTIVE'
        variants.append((p, p, '0', en))

import hashlib
for (p, name, sharpen, enum) in variants:
    src=f'{root}/sdk/src/backends/vk/shaders/fsr3upscaler/{p}.glsl'
    spv=f'{outdir}/{name}.spv'
    vdefs=list(defs)
    vdefs=[d for d in vdefs if not d.startswith('-DFFX_FSR3UPSCALER_OPTION_APPLY_SHARPENING=')]
    vdefs.append('-DFFX_FSR3UPSCALER_OPTION_APPLY_SHARPENING='+sharpen)
    cmd=[gl,'-V','--target-env','vulkan1.2','-S','comp','-e','CS','-q']+vdefs+[f'-I{root}/sdk/include/FidelityFX/gpu','-o',spv,src]
    r=subprocess.run(cmd,capture_output=True,text=True)
    if r.returncode!=0:
        print('FAIL',p,r.stderr[-2000:]); sys.exit(1)
    srv=[];uav=[];cb=[]
    for line in r.stdout.splitlines():
        m=re.match(r'(\w+): .*binding (\d+), stages',line)
        if not m: continue
        nm,bind=m.group(1),int(m.group(2))
        if nm.startswith('r_'):
            srv.append((nm,bind))
        elif nm.startswith('rw_'):
            uav.append((nm,bind))
        elif nm.startswith('cb'):
            norm={'cbFSR3UPSCALER_t':'cbFSR3Upscaler','cbSPD_t':'cbSPD','cbRCAS_t':'cbRCAS','cbGenerateReactive_t':'cbGenerateReactive'}.get(nm,nm.rstrip('_t'))
            cb.append((norm,bind))
    srv=sorted(set(srv), key=lambda x:x[1]); uav=sorted(set(uav), key=lambda x:x[1]); cb=sorted(set(cb), key=lambda x:x[1])
    meta[name]=(srv,uav,cb)
    data=open(spv,'rb').read()
    header.append(f'alignas(4) static const uint8_t blob_{name}[] = {{')
    for i in range(0,len(data),16):
        header.append(','.join(f'0x{b:02x}' for b in data[i:i+16])+',')
    header.append('};')
    print(name,'srv',[n for n,b in srv],'uav',[n for n,b in uav],'cb',cb,'bytes',len(data))

for name,(srv,uav,cb) in meta.items():
    def arr(typ,nm,values):
        header.append(f'static const {typ} {nm}[] = {{{", ".join(str(v) for v in values)}}};')
    def names(nm,values):
        header.append(f'static const char* {nm}[] = {{{", ".join(chr(34)+v+chr(34) for v in values)}}};')
    names(f'srv_names_{name}',[n for n,b in srv]); arr('uint32_t',f'srv_bind_{name}',[b for n,b in srv])
    header.append(f'static const uint32_t srv_cnt_{name}[] = {{{", ".join("1" for _ in srv)}}};')
    header.append(f'static const uint32_t srv_spc_{name}[] = {{{", ".join("0" for _ in srv)}}};')
    names(f'uav_names_{name}',[n for n,b in uav]); arr('uint32_t',f'uav_bind_{name}',[b for n,b in uav])
    header.append(f'static const uint32_t uav_cnt_{name}[] = {{{", ".join("1" for _ in uav)}}};')
    header.append(f'static const uint32_t uav_spc_{name}[] = {{{", ".join("0" for _ in uav)}}};')
    names(f'cb_names_{name}',[n for n,b in cb]); arr('uint32_t',f'cb_bind_{name}',[b for n,b in cb])
    header.append(f'static const uint32_t cb_cnt_{name}[] = {{{", ".join("1" for _ in cb)}}};')
    header.append(f'static const uint32_t cb_spc_{name}[] = {{{", ".join("0" for _ in cb)}}};')
    header.append(f'static const FfxShaderBlob blob_info_{name} = {{ blob_{name}, sizeof(blob_{name}), {len(cb)}, {len(srv)}, {len(uav)}, 0, 0, 0, 0, '
                  f'cb_names_{name}, cb_bind_{name}, cb_cnt_{name}, cb_spc_{name}, '
                  f'srv_names_{name}, srv_bind_{name}, srv_cnt_{name}, srv_spc_{name}, '
                  f'uav_names_{name}, uav_bind_{name}, uav_cnt_{name}, uav_spc_{name}, '
                  f'nullptr,nullptr,nullptr,nullptr, nullptr,nullptr,nullptr,nullptr, '
                  f'nullptr,nullptr,nullptr,nullptr, nullptr,nullptr,nullptr,nullptr }};')
header.append('static const FfxShaderBlob* GetBlob(FfxFsr3UpscalerPass pass) {')
header.append('    switch (pass) {')
for (p, name, sharpen, enum) in variants:
    header.append(f'        case {enum}: return &blob_info_{name};')
header.append('        default: return nullptr;')
header.append('    }')
header.append('}')
header.append(f'}} // namespace fsr3blobs_{variant}')
path = f'{outdir}/fsr3_fixed_blobs_{variant}.h'
open(path,'w').write('\n'.join(header)+'\n')
print('wrote',path)
