//! 可选、只读的 NTFS 目录加速。仅查询现有日志，不创建和调整日志，不枚举文件内容。
use anyhow::{bail, ensure, Context, Result};
use platform::{pipe::Pipe, security::owned, wide};
use search::{
    can_list,
    protocol::{Journal, Update, MAX_FOLDERS},
    Volume,
};
use std::{
    collections::{HashMap, HashSet},
    os::windows::io::{AsRawHandle, OwnedHandle},
    path::{Path, PathBuf},
    ptr::{null, null_mut},
    sync::atomic::{AtomicBool, Ordering},
};
use windows_sys::Win32::{
    Foundation::*,
    Security::*,
    Storage::FileSystem::*,
    System::{Pipes::ImpersonateNamedPipeClient, Threading::*, IO::DeviceIoControl},
};

const QUERY: u32 = 0x900f4;
const DELTA: u32 = 0x900bb;
const ENUM: u32 = 0x900b3;
const ID_MASK: u64 = 0x0000ffffffffffff;

fn under_client<T>(pipe: &Pipe, work: impl FnOnce() -> Result<T>) -> Result<T> {
    struct Revert;
    impl Drop for Revert {
        fn drop(&mut self) {
            if unsafe { RevertToSelf() } == 0 {
                std::process::abort()
            }
        }
    }
    unsafe {
        ensure!(ImpersonateNamedPipeClient(pipe.raw()) != 0, "无法确认调用用户");
        let _guard = Revert;
        let mut raw = null_mut();
        ensure!(OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, 1, &mut raw) != 0, "用户令牌不可读");
        let token = owned(raw)?;
        let mut level = 0i32;
        ensure!(
            GetTokenInformation(
                token.as_raw_handle(),
                TokenImpersonationLevel,
                (&mut level as *mut i32).cast(),
                4,
                &mut 0
            ) != 0
                && level >= SecurityImpersonation,
            "权限检查失败"
        );
        work()
    }
}
struct VolumeReader<'a> {
    disk: OwnedHandle,
    root: String,
    buffer: Vec<u8>,
    stop: &'a AtomicBool,
}
fn u64_at(buf: &[u8], i: usize) -> u64 {
    u64::from_le_bytes(buf[i..i + 8].try_into().unwrap())
}
fn u32_at(buf: &[u8], i: usize) -> u32 {
    u32::from_le_bytes(buf[i..i + 4].try_into().unwrap())
}
fn u16_at(buf: &[u8], i: usize) -> u16 {
    u16::from_le_bytes(buf[i..i + 2].try_into().unwrap())
}
/// 只解析布局已知且长度完整的 V2 记录。遇到不认识的版本，客户端回退到普通扫描。
fn parse(page: &[u8], names: bool, mut visit: impl FnMut(u64, u64, String)) -> Result<()> {
    ensure!(page.len() >= 8, "日志页不完整");
    let mut pos = 8;
    while pos < page.len() {
        let row = &page[pos..];
        ensure!(row.len() >= 60 && u16_at(row, 4) == 2, "记录版本不匹配");
        let len = u32_at(row, 0) as usize;
        ensure!((60..=row.len()).contains(&len), "记录截断");
        let attributes = u32_at(row, 52);
        if !names
            || attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)
                == FILE_ATTRIBUTE_DIRECTORY
        {
            let name = if names {
                let n = u16_at(row, 56) as usize;
                let offset = u16_at(row, 58) as usize;
                ensure!(
                    n > 0 && n.is_multiple_of(2) && offset >= 60 && offset + n <= len,
                    "目录名称范围错误"
                );
                let units = row[offset..offset + n]
                    .as_chunks::<2>()
                    .0
                    .iter()
                    .map(|p| u16::from_le_bytes([p[0], p[1]]))
                    .collect::<Vec<_>>();
                let name = String::from_utf16(&units)?;
                ensure!(!name.contains(['/', ':', '\\', '\0']) && name != "..", "目录名称错误");
                name
            } else {
                String::new()
            };
            visit(u64_at(row, 8), u64_at(row, 16), name)
        }
        pos += len;
    }
    Ok(())
}
impl<'a> VolumeReader<'a> {
    fn open(v: &Volume, stop: &'a AtomicBool) -> Result<Self> {
        let id = &v.id;
        ensure!(id.len() == 32 && v.ntfs && !v.portable, "卷不符合加速要求");
        let path = format!(
            r"\\?\Volume{{{}-{}-{}-{}-{}}}",
            &id[..8],
            &id[8..12],
            &id[12..16],
            &id[16..20],
            &id[20..]
        );
        let disk = unsafe {
            owned(CreateFileW(wide(path).as_ptr(), GENERIC_READ, 7, null(), OPEN_EXISTING, 0, null_mut()))?
        };
        Ok(Self { disk, root: v.root.clone(), buffer: vec![0; 1 << 20], stop })
    }
    fn check(&self) -> Result<()> {
        ensure!(!self.stop.load(Ordering::Acquire), "服务已停止");
        Ok(())
    }
    fn io(&mut self, code: u32, input: &[u8]) -> Result<&[u8]> {
        self.check()?;
        let mut n = 0;
        let ok = unsafe {
            DeviceIoControl(
                self.disk.as_raw_handle(),
                code,
                if input.is_empty() { null() } else { input.as_ptr().cast() },
                input.len() as _,
                self.buffer.as_mut_ptr().cast(),
                self.buffer.len() as _,
                &mut n,
                null_mut(),
            )
        };
        if ok == 0 {
            let error = platform::last_error();
            if code == ENUM && error.raw_os_error() == Some(ERROR_HANDLE_EOF as i32) {
                return Ok(&[]);
            }
            return Err(error.into());
        }
        Ok(&self.buffer[..n as usize])
    }
    fn read(&mut self, previous: Journal, pipe: &Pipe) -> Result<Update> {
        let info = self.io(QUERY, &[])?;
        ensure!(info.len() >= 32, "日志元数据无效");
        let current = Journal { id: u64_at(info, 0), next: u64_at(info, 16) as i64 };
        let first = u64_at(info, 8) as i64;
        if previous.id != 0
            && previous.id == current.id
            && previous.next >= first
            && previous.next <= current.next
        {
            if let Some(delta) = self.delta(previous, current, pipe)? {
                return Ok(delta);
            }
        }
        self.full(current, pipe)
    }
    fn full(&mut self, point: Journal, pipe: &Pipe) -> Result<Update> {
        let mut tree = HashMap::<u64, Vec<(u64, String)>>::new();
        let mut root_id = None;
        let mut input = [0u8; 24];
        input[16..].copy_from_slice(&i64::MAX.to_le_bytes());
        loop {
            let page = self.io(ENUM, &input)?;
            if page.is_empty() {
                break;
            }
            parse(page, true, |id, parent, name| {
                if parent & ID_MASK == 5 {
                    root_id = Some(parent)
                }
                if id != parent && name != "." {
                    tree.entry(parent).or_default().push((id, name))
                }
            })?;
            ensure!(u64_at(page, 0) > u64_at(&input, 0), "索引游标未推进");
            input[..8].copy_from_slice(&page[..8])
        }
        let root_id = root_id.context("未定位卷根目录")?;
        let root = Path::new(&self.root);
        // 只有请求用户能够逐级列举的路径才会序列化，原始磁盘记录绝不交给客户端。
        under_client(pipe, || {
            let mut verified = HashSet::new();
            let mut dirs = Vec::new();
            let mut pending = vec![(root_id, root.to_owned())];
            while let Some((id, path)) = pending.pop() {
                self.check()?;
                if !can_list(&path, root, &mut verified) {
                    continue;
                }
                dirs.push(path.to_string_lossy().into_owned());
                ensure!(dirs.len() <= MAX_FOLDERS, "目录数量超出限制");
                if let Some(children) = tree.remove(&id) {
                    pending.extend(children.into_iter().map(|(k, n)| (k, path.join(n))))
                }
            }
            Ok(Update { point, full: true, folders: dirs })
        })
    }
    fn delta(&mut self, previous: Journal, point: Journal, pipe: &Pipe) -> Result<Option<Update>> {
        let mut cursor = previous.next;
        let mut parents = HashSet::new();
        let mut req = [0u8; 40];
        req[8..12].copy_from_slice(&u32::MAX.to_le_bytes());
        req[32..].copy_from_slice(&point.id.to_le_bytes());
        while cursor < point.next {
            req[..8].copy_from_slice(&cursor.to_le_bytes());
            let buf = self.io(DELTA, &req)?;
            parse(buf, false, |_, parent, _| {
                if parent != 0 {
                    parents.insert(parent);
                }
            })?;
            let next = u64_at(buf, 0) as i64;
            if next <= cursor || parents.len() > 50000 {
                return Ok(None);
            }
            cursor = next;
        }
        let mut paths = Vec::new();
        let mut temp = vec![0; 32768];
        for id in parents {
            self.check()?;
            // 目录已被删除或卷标识被复用时，不能依赖旧路径推断。退回全量校验。
            let Some(dir) = self.resolve(id, &mut temp) else { return Ok(None) };
            paths.push(dir)
        }
        let root = Path::new(&self.root);
        under_client(pipe, || {
            let mut checked = HashSet::new();
            let mut folders = vec![];
            for p in paths {
                self.check()?;
                if can_list(&p, root, &mut checked) {
                    folders.push(p.to_string_lossy().into_owned())
                }
            }
            Ok(Some(Update { point, folders, full: false }))
        })
    }
    fn resolve(&self, id: u64, out: &mut [u16]) -> Option<PathBuf> {
        if id & ID_MASK == 5 {
            return Some(self.root.clone().into());
        }
        unsafe {
            let d = FILE_ID_DESCRIPTOR {
                dwSize: size_of::<FILE_ID_DESCRIPTOR>() as _,
                Type: FileIdType,
                Anonymous: FILE_ID_DESCRIPTOR_0 { FileId: id as _ },
            };
            let h = owned(OpenFileById(
                self.disk.as_raw_handle(),
                &d,
                0,
                7,
                null(),
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            ))
            .ok()?;
            let len =
                GetFinalPathNameByHandleW(h.as_raw_handle(), out.as_mut_ptr(), out.len() as _, 0) as usize;
            if len == 0 || len >= out.len() {
                return None;
            }
            let name = String::from_utf16(&out[..len]).ok()?;
            let p = name.strip_prefix(r"\\?\")?;
            p.starts_with(&self.root).then(|| PathBuf::from(p))
        }
    }
}
pub fn fetch(v: Volume, previous: Journal, pipe: &Pipe, stop: &AtomicBool) -> Result<Update> {
    let mut reader = VolumeReader::open(&v, stop)?;
    let update = reader.read(previous, pipe)?;
    if Volume::at(v.root.as_bytes()[0]).as_ref() != Some(&v) {
        bail!("卷已改变")
    }
    Ok(update)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn usn_page_is_strict() {
        let mut p = vec![0u8; 72];
        p[8] = 64;
        p[12] = 2;
        p[60] = 16;
        p[64] = 2;
        p[66] = 60;
        p[68] = b'A';
        let mut result = vec![];
        parse(&p, true, |_, _, s| result.push(s)).unwrap();
        assert_eq!(result, vec!["A"]);
        assert!(parse(&p[..71], true, |_, _, _| {}).is_err());
        p[12] = 3;
        assert!(parse(&p, false, |_, _, _| {}).is_err());
        p[12] = 2;
        p[68] = b'\\';
        assert!(parse(&p, true, |_, _, _| {}).is_err());
        p[61] = 4;
        parse(&p, true, |_, _, _| panic!("不应返回重解析点")).unwrap()
    }
}
