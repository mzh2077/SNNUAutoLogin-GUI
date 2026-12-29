fn main() {
    println!("cargo:rerun-if-changed=resources/app.manifest");
    println!("cargo:rerun-if-changed=resources/manifest.o");

    // 资源对象由 windres 从 resources/app.rc 编译（命令见 README）。
    // 用 GNU 工具链时 GPUI 的 windows-manifest 特性不可用（需要 rc.exe），
    // 所以这里把应用清单（Common Controls v6 + DPI 感知）直接链接进 exe。
    let root = std::path::PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").unwrap());
    let obj = root.join("resources").join("manifest.o");
    if obj.exists() {
        println!("cargo:rustc-link-arg-bins={}", obj.display());
    } else {
        println!(
            "cargo:warning=resources/manifest.o 不存在，exe 将没有应用清单（启动会因 comctl32 v5 缺少 TaskDialogIndirect 而失败）"
        );
    }
}
