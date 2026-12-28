fn main() {
    println!("cargo:rerun-if-changed=recorder.rc");
    println!("cargo:rerun-if-changed=../moying/app.manifest");
    embed_resource::compile("recorder.rc", embed_resource::NONE).manifest_required().expect("编译录制资源");
    println!("cargo:rustc-link-arg-bins=/MANIFEST:NO");
}
