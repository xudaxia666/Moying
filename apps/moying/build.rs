fn main() {
    println!("cargo:rerun-if-env-changed=MOYING_HOTKEY_EXE");
    println!("cargo:rerun-if-env-changed=MOYING_INDEX_HASH");
    println!("cargo:rerun-if-env-changed=MOYING_RECORDER_HASH");
    let file = std::path::PathBuf::from(std::env::var_os("OUT_DIR").unwrap()).join("helper.bin");
    if let Some(path) = std::env::var_os("MOYING_HOTKEY_EXE") {
        println!("cargo:rerun-if-changed={}", path.to_string_lossy());
        std::fs::copy(path, file).expect("嵌入原生热键助手");
    } else {
        std::fs::write(file, []).unwrap();
    }
    println!("cargo:rerun-if-changed=app.rc");
    println!("cargo:rerun-if-changed=app.manifest");
    println!("cargo:rerun-if-changed=../../assets/moying.ico");
    embed_resource::compile("app.rc", embed_resource::NONE).manifest_required().expect("编译窗口资源");
    println!("cargo:rustc-link-arg-bins=/MANIFEST:NO");
}
