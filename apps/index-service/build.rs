fn main() {
    println!("cargo:rerun-if-changed=service.rc");
    embed_resource::compile("service.rc", embed_resource::NONE).manifest_required().expect("编译服务资源");
}
