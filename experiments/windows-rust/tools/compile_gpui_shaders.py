"""把 GPUI 的 D3D11 着色器（shaders.hlsl）离线编译成 .cso。

为什么需要它：gpui_renderer_d3d11 的 build.rs 在 Windows 上默认调用 fxc.exe
（Windows SDK 自带）。本实验环境没装 Visual Studio / Windows SDK，于是用系统
自带的 d3dcompiler_47.dll（D3DCompile）按同样的入口点与 profile 预先编译，
再通过 GPUI_SHADERS_DIR 指给 build.rs（见 .cargo/config.toml）。

用法：
    python tools/compile_gpui_shaders.py <gpui_renderer_d3d11-0.3.0 目录> [--release] [--out shaders]

源码位置通常在 cargo 缓存里：
    ~/.cargo/registry/src/<镜像目录>/gpui_renderer_d3d11-0.3.0/src/shaders.hlsl
"""
import ctypes
import os
import sys

MODULES = ["quad", "opaque_quad", "shadow", "path_tile", "underline",
           "monochrome_sprite", "subpixel_sprite", "polychrome_sprite"]
STAGES = [("vertex", "vs"), ("fragment", "ps")]

# D3DCOMPILE 标志：DEBUG=1, SKIP_OPTIMIZATION=16, OPTIMIZATION_LEVEL3=1<<15
DEBUG_FLAGS = 1 | 16
RELEASE_FLAGS = 1 << 15

dll = ctypes.WinDLL("d3dcompiler_47.dll")
dll.D3DCompile.argtypes = [
    ctypes.c_void_p, ctypes.c_size_t, ctypes.c_char_p, ctypes.c_void_p,
    ctypes.c_void_p, ctypes.c_char_p, ctypes.c_char_p, ctypes.c_uint,
    ctypes.c_uint, ctypes.POINTER(ctypes.c_void_p), ctypes.POINTER(ctypes.c_void_p),
]
dll.D3DCompile.restype = ctypes.c_long


def blob_bytes(blob):
    vtbl = ctypes.cast(blob, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p)))[0]
    get_ptr = ctypes.WINFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p)(vtbl[3])
    get_size = ctypes.WINFUNCTYPE(ctypes.c_size_t, ctypes.c_void_p)(vtbl[4])
    size = get_size(blob)
    data = ctypes.string_at(get_ptr(blob), size)
    release = ctypes.WINFUNCTYPE(ctypes.c_ulong, ctypes.c_void_p)(vtbl[2])
    release(blob)
    return data


def compile_one(src, entry, target, flags):
    code = ctypes.c_void_p()
    err = ctypes.c_void_p()
    hr = dll.D3DCompile(src, len(src), b"shaders.hlsl", None, None,
                        entry.encode(), target.encode(), flags, 0,
                        ctypes.byref(code), ctypes.byref(err))
    if hr < 0:
        msg = blob_bytes(err) if err.value else b""
        raise RuntimeError(f"{entry} ({target}) 编译失败 hr=0x{hr & 0xFFFFFFFF:08X}: {msg.decode('utf-8', 'replace')}")
    if err.value:
        blob_bytes(err)
    return blob_bytes(code)


def main():
    args = sys.argv[1:]
    if not args or args[0].startswith("-"):
        print(__doc__)
        return 1
    crate_dir = os.path.abspath(args[0])
    release = "--release" in args
    out = "shaders"
    if "--out" in args:
        out = args[args.index("--out") + 1]
    hlsl = os.path.join(crate_dir, "src", "shaders.hlsl")
    if not os.path.isfile(hlsl):
        print(f"找不到 {hlsl}")
        return 1

    os.makedirs(out, exist_ok=True)
    src = open(hlsl, "rb").read()
    flags = RELEASE_FLAGS if release else DEBUG_FLAGS
    for module in MODULES:
        for entry_suffix, file_suffix in STAGES:
            entry = f"{module}_{entry_suffix}"
            target = f"{file_suffix}_4_1"
            data = compile_one(src, entry, target, flags)
            path = os.path.join(out, f"{module}_{file_suffix}.cso")
            with open(path, "wb") as f:
                f.write(data)
            print(f"{os.path.basename(path):32s} {len(data):8d} bytes")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
