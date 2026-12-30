use crate::index::{fold, Block, GROUPS};
use hashbrown::HashTable;
use std::{
    collections::{hash_map::RandomState, BTreeMap, BTreeSet},
    hash::BuildHasher,
    sync::Arc,
};

struct Slot {
    hash: u64,
    block: u32,
    group: u16,
    seen: bool,
}

// 每卷只常驻一份原生目录和条目。表中保存位置，哈希命中必须再次核对原始路径。
#[derive(Default)]
pub struct Catalog {
    pub blocks: Vec<Arc<Block>>,
    lookup: HashTable<Slot>,
    hash: RandomState,
    pub count: u32,
    pub revision: u64,
    // 未建库时无需再复制整卷路径。超过上限也退回完整保存，避免大量删除无限占用内存。
    pending: Option<BTreeSet<String>>,
}

pub(crate) const MAX_CHANGES: usize = 65_536;

impl Catalog {
    pub(crate) fn saved(&mut self) {
        self.pending = Some(BTreeSet::new());
    }
    pub(crate) fn pending(&self) -> Option<&BTreeSet<String>> {
        self.pending.as_ref()
    }
    pub(crate) fn changed(&mut self, path: &str) {
        if let Some(paths) = &mut self.pending {
            paths.insert(path.to_owned());
            if paths.len() > MAX_CHANGES {
                self.pending = None;
            }
        }
    }
    pub(crate) fn directory(&self, path: &str) -> Option<(Arc<Block>, usize)> {
        let s = self.find(path)?;
        Some((self.blocks[s.block as usize].clone(), s.group as usize))
    }
    pub fn len(&self) -> usize {
        self.lookup.len()
    }
    fn find(&self, path: &str) -> Option<&Slot> {
        let h = self.hash.hash_one(path);
        self.lookup
            .find(h, |s| s.hash == h && self.blocks[s.block as usize].dirs.exact(s.group as usize, path))
    }
    pub fn get(&self, path: &str) -> Option<(&Block, usize)> {
        let s = self.find(path)?;
        Some((&self.blocks[s.block as usize], s.group as usize))
    }
    fn register(&mut self, b: usize, i: usize, path: &str) {
        let hash = self.hash.hash_one(path);
        self.lookup
            .insert_unique(hash, Slot { hash, block: b as u32, group: i as u16, seen: true }, |s| s.hash);
    }
    fn adjusted(&self, add: usize, remove: usize) -> Result<u32, ()> {
        let n = self.count as usize - remove + add;
        if n > i32::MAX as usize {
            return Err(());
        }
        Ok(n as u32)
    }
    pub fn clear(&mut self) {
        *self = Self { revision: self.revision.wrapping_add(1), ..Self::default() };
    }
    // 旧缓存分块校验后发布，加载失败时整卷作废，由原有权限扫描恢复。
    pub fn import(&mut self, b: Block) -> Result<(), ()> {
        let pos = self.blocks.len();
        let new_count = self.adjusted(b.data.len(), 0)?;
        let block = Arc::new(b);
        self.blocks.push(block.clone());
        let mut buf = Vec::new();
        for i in 0..block.len() {
            let path = block.dirs.read(i, &mut buf);
            if self.find(path).is_some() {
                self.clear();
                return Err(());
            }
            self.register(pos, i, path);
        }
        self.count = new_count;
        self.revision += 1;
        Ok(())
    }
    pub fn begin_scan(&mut self) {
        for s in self.lookup.iter_mut() {
            s.seen = false;
        }
    }
    pub fn put(&mut self, b: Block) -> Result<(), ()> {
        if b.len() != 1 {
            return Err(());
        }
        let mut key = Vec::new();
        let path = b.dirs.read(0, &mut key);
        let h = self.hash.hash_one(path);
        let old = self
            .lookup
            .find_mut(h, |s| s.hash == h && self.blocks[s.block as usize].dirs.exact(s.group as usize, path));
        if let Some(s) = old {
            s.seen = true;
            let pos = s.block as usize;
            let i = s.group as usize;
            let old = &self.blocks[pos];
            let range = old.range(i);
            let next_count = self.adjusted(b.data.len(), range.len())?;
            let mut buf = Vec::new();
            let same_names = range.len() == b.data.len()
                && range.clone().enumerate().all(|(j, k)| old.names.exact(k, b.names.read(j, &mut buf)));
            if same_names {
                if old.data[range.clone()] == b.data {
                    return Ok(());
                }
                // 仅修改时间变化时复用文本。仍有查询或落盘持有旧版时只复制这一块。
                Arc::make_mut(&mut self.blocks[pos]).data[range].copy_from_slice(&b.data);
            } else {
                let mut replacement = Block::default();
                for k in 0..old.len() {
                    if k == i {
                        replacement.append(&b, 0)?;
                    } else {
                        replacement.append(old, k)?;
                    }
                }
                replacement.compact();
                self.blocks[pos] = Arc::new(replacement);
            }
            self.count = next_count;
        } else {
            if self.blocks.last().is_none_or(|last| last.len() == GROUPS) {
                self.import(b)?;
                self.changed(path);
                return Ok(());
            }
            let pos = self.blocks.len() - 1;
            let i = self.blocks[pos].len();
            let next_count = self.adjusted(b.data.len(), 0)?;
            let target = Arc::make_mut(&mut self.blocks[pos]);
            // 在追加前检查块内偏移上限，失败不得留下半个目录。
            if target.names.bytes.len() + b.names.bytes.len() > u32::MAX as usize {
                return Err(());
            }
            target.append(&b, 0)?;
            if target.len() == GROUPS {
                target.compact();
            }
            self.register(pos, i, path);
            self.count = next_count;
        }
        self.changed(path);
        self.revision += 1;
        Ok(())
    }

    // 有路径时移除目录及其子树，无路径时只剔除本轮全量扫描未访问到的目录。
    pub fn remove(&mut self, root: Option<&str>) -> Result<(), ()> {
        let prefix = root.map(fold);
        let mut removed = BTreeMap::<usize, Vec<bool>>::new();
        for slot in self.lookup.iter() {
            let pos = slot.block as usize;
            let b = &self.blocks[pos];
            let i = slot.group as usize;
            let discard = match &prefix {
                Some(p) => {
                    let key = b.dirs.key(i);
                    key.starts_with(p.as_bytes())
                        && (key.len() == p.len() || p.ends_with('\\') || key.get(p.len()) == Some(&b'\\'))
                }
                None => !slot.seen,
            };
            if discard {
                removed.entry(pos).or_insert_with(|| vec![false; b.len()])[i] = true;
            }
        }
        if removed.is_empty() {
            return Ok(());
        }
        // 先完成重排再更新查找表，旧读者始终持有原有 Arc。
        let mut remap = BTreeMap::new();
        for (pos, deleted) in removed {
            let old = &self.blocks[pos];
            let mut next = Block::default();
            let mut indices = vec![None; old.len()];
            for i in 0..old.len() {
                if !deleted[i] {
                    indices[i] = Some(next.len() as u16);
                    next.append(old, i)?;
                }
            }
            next.compact();
            remap.insert(pos, (indices, next));
        }
        self.lookup.retain(|s| {
            if let Some((indices, _)) = remap.get(&(s.block as usize)) {
                if let Some(n) = indices[s.group as usize] {
                    s.group = n;
                } else {
                    return false;
                }
            }
            true
        });
        let mut buf = Vec::new();
        for (pos, (indices, next)) in remap {
            // 块号和组号会随删除重排，落盘按原始完整路径逐个记录，包含已消失的子目录。
            if self.pending.is_some() {
                for (i, index) in indices.iter().enumerate() {
                    if index.is_none() {
                        let path = self.blocks[pos].dirs.read(i, &mut buf);
                        self.changed(path);
                    }
                }
            }
            self.count -= (self.blocks[pos].data.len() - next.data.len()) as u32;
            self.blocks[pos] = Arc::new(next);
        }
        while self.blocks.last().is_some_and(|b| b.len() == 0) {
            self.blocks.pop();
        }
        self.revision += 1;
        Ok(())
    }
}
