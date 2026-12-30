# 用相同的合成样本、计数器和逻辑时钟运行两次 Release 测试，不切换当前工作树。
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$baseline = '338a7bffaff706a0389d37b810e6a1c8cbd52de5'
$target = [System.IO.Directory]::CreateDirectory((Join-Path $repo 'target')).FullName
$temp = Join-Path $target ('index-baseline-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $temp

function Measure-IndexWrites([string]$workspace) {
    Push-Location -LiteralPath $workspace
    try {
        cargo test --locked --offline -p search --release engine::write_volume::index_write_volume -- --exact --ignored --nocapture --test-threads=1
        if ($LASTEXITCODE -ne 0) { throw '索引写入实测失败' }
    } finally {
        Pop-Location
    }
}

try {
    $archive = Join-Path $temp 'source.tar'
    git -C $repo archive --format=tar --output=$archive $baseline .cargo Cargo.toml Cargo.lock crates apps xtask assets tests/fixtures
    if ($LASTEXITCODE -ne 0) { throw '请先确认本地 Git 历史中有 2.0.7 基线' }
    tar.exe -xf $archive -C $temp
    if ($LASTEXITCODE -ne 0) { throw '无法解包基线' }

    # 旧版保存时钟内联在 Scanner::run。仅在临时副本中接入测试时钟和原有 Scanner::write。
    $adapter = @'
impl Scanner {
    fn new(volume: Volume, storage: Storage, options: Options) -> Self {
        Self {
            root: PathBuf::from(&volume.root),
            index: Arc::new(Index::new(volume, options.update_interval_seconds)),
            filter: Exclusions::new(&options, &storage.path),
            storage, options, journal: Journal::default(), retry: None,
        }
    }
}
#[derive(Default)]
struct Persistence {
    saved: u64,
    last: Duration,
}
impl Persistence {
    fn flush(&mut self, s: &Scanner, now: Duration, force: bool) -> Result<()> {
        let interval = s.index.interval.load(Ordering::Acquire).clamp(0, 86400) as u64;
        if s.index.revision() != self.saved
            && (force || now - self.last >= Duration::from_secs(900.max(interval)))
        {
            s.write()?;
            self.saved = s.index.revision();
            self.last = now;
        }
        Ok(())
    }
}
'@
    $engine = Join-Path $temp 'crates\search\src\engine'
    $null = New-Item -ItemType Directory -Path $engine
    $source = [System.IO.File]::ReadAllText((Join-Path $repo 'crates\search\src\engine\write_volume.rs'))
    if (!$source.Contains('save = s.load()?;')) { throw '基线适配器需与测试入口同步' }
    $source = $source.Replace('save = s.load()?;', 's.load()?; save = Persistence::default();')
    [System.IO.File]::WriteAllText((Join-Path $engine 'write_volume.rs'), $source + [Environment]::NewLine + $adapter)
    [System.IO.File]::AppendAllText($engine + '.rs', [Environment]::NewLine + '#[cfg(test)] mod write_volume;')
    Write-Output "2.0.7 $baseline"
    Measure-IndexWrites $temp
    Write-Output '当前工作树'
    Measure-IndexWrites $repo
} finally {
    $dir = Get-Item -LiteralPath $temp
    if ($dir.FullName -ceq $temp -and $dir.Parent.FullName -ceq $target -and !$dir.LinkType) {
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
