use crate::{
    bridge::{guard, input, Engine},
    cache::{self, Allow, Meta, Stopped},
    catalog::Catalog,
    index::Block,
    query::Results,
};
use std::{
    os::windows::io::RawHandle,
    str,
    sync::{
        atomic::{AtomicBool, Ordering},
        Mutex,
    },
};

type Store = Mutex<Catalog>;
unsafe fn string<'a>(bytes: *const u8, len: i32) -> Result<&'a str, ()> {
    str::from_utf8(input(bytes, len)?).map_err(|_| ())
}

#[no_mangle]
pub extern "C" fn my_abi() -> u32 {
    // 查询支持音频和压缩包。磁盘快照格式独立，现有索引可直接复用。
    0x4d590203
}
#[no_mangle]
pub extern "C" fn my_store() -> *mut Store {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn my_release(s: *mut Store) {
    if !s.is_null() {
        drop(Box::from_raw(s));
    }
}
#[no_mangle]
pub unsafe extern "C" fn my_stats(s: *const Store, version: *mut u64) -> i32 {
    guard(|| {
        let c = s.as_ref().ok_or(())?.lock().map_err(|_| ())?;
        *version.as_mut().ok_or(())? = c.revision;
        Ok(c.count as i32)
    })
}
#[no_mangle]
pub unsafe extern "C" fn my_put(s: *const Store, data: *const u8, len: i32) -> i32 {
    guard(|| {
        let block = Block::read(input(data, len)?)?;
        s.as_ref().ok_or(())?.lock().map_err(|_| ())?.put(block)?;
        Ok(0)
    })
}
#[no_mangle]
pub unsafe extern "C" fn my_children(
    s: *const Store,
    path: *const u8,
    len: i32,
    dst: *mut u8,
    cap: i32,
) -> i32 {
    guard(|| {
        let catalog = s.as_ref().ok_or(())?.lock().map_err(|_| ())?;
        let Some((b, i)) = catalog.get(string(path, len)?) else {
            return Ok(0);
        };
        if cap == 0 {
            return Ok(1);
        }
        if dst.is_null() || cap < 0 {
            return Err(());
        }
        let mut out = vec![0u8];
        for j in b.range(i) {
            if b.data[j] < 0 {
                b.names.write(j, &mut out);
            }
        }
        let size = i32::try_from(out.len()).map_err(|_| ())?;
        if cap >= size {
            std::ptr::copy_nonoverlapping(out.as_ptr(), dst, out.len());
        }
        Ok(size)
    })
}
#[no_mangle]
pub unsafe extern "C" fn my_drop_tree(s: *const Store, path: *const u8, len: i32) -> i32 {
    guard(|| {
        if len == 0 {
            return Err(());
        }
        s.as_ref()
            .ok_or(())?
            .lock()
            .map_err(|_| ())?
            .remove(Some(string(path, len)?))?;
        Ok(0)
    })
}
#[no_mangle]
pub unsafe extern "C" fn my_scan(s: *const Store, op: i32) -> i32 {
    guard(|| {
        let mut c = s.as_ref().ok_or(())?.lock().map_err(|_| ())?;
        match op {
            1 => c.begin_scan(),
            2 => c.remove(None)?,
            3 => c.clear(),
            _ => return Err(()),
        }
        Ok(0)
    })
}
#[no_mangle]
pub unsafe extern "C" fn my_load(
    s: *const Store,
    file: RawHandle,
    meta: *const u8,
    len: i32,
    allow: Allow,
    stopped: Stopped,
    id: *mut u64,
    next: *mut i64,
) -> i32 {
    guard(|| {
        let m = Meta::parse(string(meta, len)?)?;
        let c = s.as_ref().ok_or(())?;
        let point = cache::load(
            cache::duplicate(file).map_err(|_| ())?,
            m,
            c,
            allow,
            stopped,
        )
        .map_err(|_| ())?;
        *id.as_mut().ok_or(())? = point.0;
        *next.as_mut().ok_or(())? = point.1;
        Ok(0)
    })
}
#[no_mangle]
pub unsafe extern "C" fn my_save(
    s: *const Store,
    file: RawHandle,
    meta: *const u8,
    len: i32,
    id: u64,
    next: i64,
    stopped: Stopped,
) -> i32 {
    guard(|| {
        let m = Meta::parse(string(meta, len)?)?;
        cache::save(
            cache::duplicate(file).map_err(|_| ())?,
            m,
            s.as_ref().ok_or(())?,
            id,
            next,
            stopped,
        )
        .map_err(|_| ())?;
        Ok(0)
    })
}
// 按卷追加不可变块的共享引用。并发写入只替换对应的块，不会改变旧查询的行位置。
#[no_mangle]
pub unsafe extern "C" fn my_capture(view: *mut Engine, s: *const Store) -> i32 {
    guard(|| {
        let e = view.as_mut().ok_or(())?;
        let c = s.as_ref().ok_or(())?.lock().map_err(|_| ())?;
        if e.total + c.count as usize > i32::MAX as usize {
            return Err(());
        }
        e.blocks
            .extend(c.blocks.iter().filter(|b| !b.data.is_empty()).cloned());
        e.total += c.count as usize;
        Ok(e.total as i32)
    })
}
// 取消信号与查询句柄分离，避免另一个线程在搜索进行时修改结果对象。
#[no_mangle]
pub extern "C" fn my_signal() -> *mut AtomicBool {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn my_cancel(signal: *const AtomicBool) {
    if let Some(s) = signal.as_ref() {
        s.store(true, Ordering::Relaxed);
    }
}
#[no_mangle]
pub unsafe extern "C" fn my_release_signal(signal: *mut AtomicBool) {
    if !signal.is_null() {
        drop(Box::from_raw(signal));
    }
}
#[no_mangle]
pub unsafe extern "C" fn my_query(
    view: *mut Engine,
    text: *const u8,
    len: i32,
    kind: i32,
    signal: *const AtomicBool,
    names: *mut i32,
) -> i32 {
    guard(|| {
        let e = view.as_mut().ok_or(())?;
        if !(0..=131072).contains(&len) {
            return Err(());
        }
        let q = string(text, len)?;
        if q.contains('\0') {
            return Err(());
        }
        e.rows = Results::query(
            &e.blocks,
            q,
            kind.try_into()?,
            false,
            signal.as_ref().ok_or(())?,
        )?;
        *names.as_mut().ok_or(())? = e.rows.names as i32;
        Ok(e.rows.total as i32)
    })
}
#[no_mangle]
pub unsafe extern "C" fn my_locate(view: *const Engine, path: *const u8, len: i32) -> i32 {
    guard(|| {
        let e = view.as_ref().ok_or(())?;
        let p = string(path, len)?;
        let split = p.rfind('\\').ok_or(())?;
        let parent = if split == 2 { &p[..3] } else { &p[..split] };
        let name = &p[split + 1..];
        for (k, b) in e.blocks.iter().enumerate() {
            for g in 0..b.len() {
                if b.dirs.exact(g, parent) {
                    return Ok(b
                        .range(g)
                        .find(|&i| b.names.exact(i, name))
                        .and_then(|i| e.rows.rank(k, i))
                        .map_or(-1, |n| n as i32));
                }
            }
        }
        Ok(-1)
    })
}
