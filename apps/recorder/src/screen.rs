//! 按窗口使用 Windows Graphics Capture，区域和整屏按显示器选择 DXGI 输出。
//! 窗口关闭、最小化或句柄被复用时拒绝继续，不把被遮挡窗口悄悄改录为桌面。
use anyhow::{bail, ensure, Context, Result};
use platform::{Pixels, Point, Rect};
use recording::{Source, Spec};
use std::{
    ptr::null_mut,
    time::{Duration, Instant},
};
use ui::window as win;
use windows::{
    core::{factory, Interface},
    Graphics::{
        Capture::*,
        DirectX::{Direct3D11::IDirect3DDevice, DirectXPixelFormat},
        SizeInt32,
    },
    Win32::{
        Foundation::{HMODULE, HWND},
        Graphics::{
            Direct3D::*,
            Direct3D11::*,
            Dxgi::{Common::*, *},
            Gdi::HMONITOR,
        },
        System::WinRT::{
            Direct3D11::{CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess},
            Graphics::Capture::IGraphicsCaptureItemInterop,
        },
    },
};
use windows_sys::Win32::{
    Graphics::Gdi::*,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};

const FORMAT: DirectXPixelFormat = DirectXPixelFormat::B8G8R8A8UIntNormalized;
pub fn validate(spec: &Spec) -> Result<()> {
    if let Source::Window { hwnd, pid } = spec.source {
        let mut now = 0;
        unsafe {
            GetWindowThreadProcessId(hwnd as _, &mut now);
            ensure!(
                pid != 0 && pid == now && IsWindowVisible(hwnd as _) != 0 && IsIconic(hwnd as _) == 0,
                "所选窗口已关闭或最小化，请重新选择。"
            );
            ensure!(
                !MonitorFromWindow(hwnd as _, MONITOR_DEFAULTTONULL).is_null(),
                "所选窗口位于屏幕外，请移回显示器后重新录制。"
            );
            let mut affinity = 0;
            ensure!(
                GetWindowDisplayAffinity(hwnd as _, &mut affinity) == 0 || affinity == 0,
                "此窗口已限制屏幕捕获。"
            );
        }
    } else {
        let info = win::monitor_info(win::monitor(spec.bounds.center()));
        ensure!(
            platform::geometry::rect(info.monitorInfo.rcMonitor) == spec.display
                && platform::string(&info.szDevice) == spec.device
                && spec.display.encloses(spec.bounds),
            "显示器位置已变化，请重新选择。"
        );
    }
    Ok(())
}
struct Device {
    d3d: ID3D11Device,
    context: ID3D11DeviceContext,
    stage: Option<ID3D11Texture2D>,
    size: (u32, u32),
}
impl Device {
    fn create(adapter: Option<&IDXGIAdapter>) -> Result<Self> {
        let (mut device, mut context) = (None, None);
        unsafe {
            D3D11CreateDevice(
                adapter,
                if adapter.is_some() { D3D_DRIVER_TYPE_UNKNOWN } else { D3D_DRIVER_TYPE_HARDWARE },
                HMODULE::default(),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                None,
                D3D11_SDK_VERSION,
                Some(&mut device),
                None,
                Some(&mut context),
            )?;
        }
        Ok(Self {
            d3d: device.context("没有可用的图形设备")?,
            context: context.context("无法取得设备上下文")?,
            stage: None,
            size: (0, 0),
        })
    }
    fn read(&mut self, src: &ID3D11Texture2D, r: Rect, pixels: &mut Pixels) -> Result<()> {
        unsafe {
            let mut desc = D3D11_TEXTURE2D_DESC::default();
            src.GetDesc(&mut desc);
            ensure!(
                desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM
                    && Rect::size(desc.Width as _, desc.Height as _).encloses(r),
                "采集像素或区域无效。"
            );
            let (w, h) = (r.w as u32, r.h as u32);
            if self.size != (w, h) || self.stage.is_none() {
                let info = D3D11_TEXTURE2D_DESC {
                    Width: w,
                    Height: h,
                    MipLevels: 1,
                    ArraySize: 1,
                    Format: desc.Format,
                    SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                    Usage: D3D11_USAGE_STAGING,
                    CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
                    ..Default::default()
                };
                self.d3d.CreateTexture2D(&info, None, Some(&mut self.stage))?;
                self.size = (w, h)
            }
            let stage = self.stage.as_ref().unwrap();
            let area = D3D11_BOX {
                left: r.x as u32,
                top: r.y as u32,
                front: 0,
                right: r.right() as u32,
                bottom: r.bottom() as u32,
                back: 1,
            };
            self.context.CopySubresourceRegion(stage, 0, 0, 0, 0, src, 0, Some(&area));
            let mut map = D3D11_MAPPED_SUBRESOURCE::default();
            self.context.Map(stage, 0, D3D11_MAP_READ, 0, Some(&mut map))?;
            // 不用带对齐填充的 RowPitch 作为成图步幅。窗口改变大小时保持初始编码尺寸并按比例居中。
            let stride = map.RowPitch as usize;
            let fit = (pixels.width() as f32 / r.w as f32).min(pixels.height() as f32 / r.h as f32);
            let dw = if (pixels.width() - r.w).abs() <= 1 {
                pixels.width()
            } else {
                (r.w as f32 * fit).round() as i32
            };
            let dh = if (pixels.height() - r.h).abs() <= 1 {
                pixels.height()
            } else {
                (r.h as f32 * fit).round() as i32
            };
            let dx = (pixels.width() - dw) / 2;
            let dy = (pixels.height() - dh) / 2;
            if dx != 0 || dy != 0 {
                pixels.bytes_mut().fill(0)
            }
            for row in 0..dh {
                let source =
                    map.pData.cast::<u8>().add((row as i64 * r.h as i64 / dh as i64) as usize * stride);
                let dst = &mut pixels.row_mut(row + dy)[dx as usize * 4..(dx + dw) as usize * 4];
                if dw == r.w || dw + 1 == r.w {
                    std::ptr::copy_nonoverlapping(source, dst.as_mut_ptr(), dst.len())
                } else {
                    for x in 0..dw {
                        let sx = (x as i64 * r.w as i64 / dw as i64) as usize;
                        std::ptr::copy_nonoverlapping(
                            source.add(sx * 4),
                            dst.as_mut_ptr().add(x as usize * 4),
                            4,
                        )
                    }
                }
            }
            self.context.Unmap(stage, 0);
        }
        Ok(())
    }
}

struct Graphics {
    device: Device,
    bridge: IDirect3DDevice,
    pool: Direct3D11CaptureFramePool,
    session: GraphicsCaptureSession,
    size: SizeInt32,
    area: Option<Rect>,
    _item: GraphicsCaptureItem,
}
impl Graphics {
    fn create(spec: &Spec) -> Result<Self> {
        ensure!(GraphicsCaptureSession::IsSupported()?, "系统不支持图形捕获。");
        let device = Device::create(None)?;
        let interop: IGraphicsCaptureItemInterop =
            factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>()?;
        let (item, area): (GraphicsCaptureItem, Option<Rect>) = unsafe {
            match spec.source {
                Source::Window { hwnd, .. } => (interop.CreateForWindow(HWND(hwnd as _))?, None),
                _ => (
                    interop.CreateForMonitor(HMONITOR(win::monitor(spec.bounds.center())))?,
                    Some(spec.bounds.shift(-spec.display.x, -spec.display.y)),
                ),
            }
        };
        let dxgi: IDXGIDevice = device.d3d.cast()?;
        let bridge: IDirect3DDevice = unsafe { CreateDirect3D11DeviceFromDXGIDevice(&dxgi)?.cast()? };
        let size = item.Size()?;
        ensure!(size.Width > 0 && size.Height > 0, "捕获窗口尺寸无效。");
        let pool = Direct3D11CaptureFramePool::CreateFreeThreaded(&bridge, FORMAT, 2, size)?;
        let session = pool.CreateCaptureSession(&item)?;
        let cursor = session.SetIsCursorCaptureEnabled(spec.cursor);
        if !spec.cursor {
            cursor.context("当前系统窗口录制不支持隐藏鼠标。")?
        }
        session.StartCapture()?;
        Ok(Self { device, bridge, pool, session, size, area, _item: item })
    }
    fn frame(&mut self, dst: &mut Pixels) -> Result<bool> {
        let frame = match self.pool.TryGetNextFrame() {
            Ok(frame) => frame,
            Err(e) if e.code().0 == 0 || e.code().0 as u32 == 0x80004003 => return Ok(false),
            Err(e) => return Err(e.into()),
        };
        let size = frame.ContentSize()?;
        if size.Width < 1 || size.Height < 1 {
            frame.Close()?;
            return Ok(false);
        }
        if size != self.size {
            frame.Close()?;
            ensure!(self.area.is_none(), "显示器尺寸已变化。");
            self.pool.Recreate(&self.bridge, FORMAT, 2, size)?;
            self.size = size;
            return Ok(false);
        }
        let access: IDirect3DDxgiInterfaceAccess = frame.Surface()?.cast()?;
        let texture: ID3D11Texture2D = unsafe { access.GetInterface()? };
        let r = self.area.unwrap_or_else(|| Rect::size(size.Width, size.Height));
        self.device.read(&texture, r, dst)?;
        frame.Close()?;
        Ok(true)
    }
}
impl Drop for Graphics {
    fn drop(&mut self) {
        let _ = self.session.Close();
        let _ = self.pool.Close();
        let _ = self.bridge.Close();
    }
}

struct Duplicate {
    device: Device,
    source: IDXGIOutputDuplication,
    crop: Rect,
    separate_pointer: bool,
}
impl Duplicate {
    fn create(spec: &Spec) -> Result<Self> {
        let monitor = win::monitor(spec.bounds.center());
        unsafe {
            let factory: IDXGIFactory1 = CreateDXGIFactory1()?;
            let mut i = 0;
            while let Ok(adapter) = factory.EnumAdapters1(i) {
                i += 1;
                let mut j = 0;
                while let Ok(output) = adapter.EnumOutputs(j) {
                    j += 1;
                    let info = output.GetDesc()?;
                    if info.Monitor.0 != monitor {
                        continue;
                    }
                    ensure!(
                        info.Rotation == DXGI_MODE_ROTATION_IDENTITY
                            || info.Rotation == DXGI_MODE_ROTATION_UNSPECIFIED,
                        "旋转屏幕使用系统图形捕获。"
                    );
                    let device = Device::create(Some(&adapter))?;
                    let source = output.cast::<IDXGIOutput1>()?.DuplicateOutput(&device.d3d)?;
                    return Ok(Self {
                        device,
                        source,
                        crop: spec.bounds.shift(-spec.display.x, -spec.display.y),
                        separate_pointer: false,
                    });
                }
            }
        }
        bail!("无法匹配显示器图形设备。")
    }
    fn frame(&mut self, dst: &mut Pixels) -> Result<bool> {
        let mut info = DXGI_OUTDUPL_FRAME_INFO::default();
        let mut resource = None;
        unsafe {
            if let Err(e) = self.source.AcquireNextFrame(8, &mut info, &mut resource) {
                if e.code() == DXGI_ERROR_WAIT_TIMEOUT {
                    return Ok(false);
                }
                return Err(e.into());
            }
            let result = (|| {
                if info.LastMouseUpdateTime != 0 {
                    self.separate_pointer = info.PointerPosition.Visible.as_bool()
                }
                let tex = resource.context("无有效屏幕纹理")?.cast::<ID3D11Texture2D>()?;
                self.device.read(&tex, self.crop, dst)?;
                Ok(true)
            })();
            self.source.ReleaseFrame()?;
            result
        }
    }
}

enum Method {
    Graphics(Graphics),
    Duplicate(Duplicate),
    System(capture::Grabber),
}
pub struct Screen {
    mode: Method,
    frame: Pixels,
    click: Option<(Instant, Point)>,
    down: bool,
}
impl Screen {
    pub fn new(spec: &Spec) -> Result<Self> {
        validate(spec)?;
        let mut frame = Pixels::new(spec.bounds.w & !1, spec.bounds.h & !1)?;
        let mode = match spec.source {
            Source::Window { .. } => {
                let windows = Graphics::create(spec).context("无法捕获该窗口，请检查系统图形捕获能力。")?;
                frame = Pixels::new(windows.size.Width & !1, windows.size.Height & !1)?;
                Method::Graphics(windows)
            }
            _ => {
                if let Some(d) = spec.cursor.then(|| Duplicate::create(spec).ok()).flatten() {
                    Method::Duplicate(d)
                } else if let Ok(g) = Graphics::create(spec) {
                    Method::Graphics(g)
                } else {
                    Method::System(capture::Grabber::new(frame.width(), frame.height())?)
                }
            }
        };
        Ok(Self { mode, frame, click: None, down: false })
    }
    pub fn name(&self) -> &'static str {
        match self.mode {
            Method::Graphics(_) => "Windows Graphics Capture",
            Method::Duplicate(_) => "DXGI",
            Method::System(_) => "Win32",
        }
    }
    pub fn size(&self) -> Rect {
        self.frame.size()
    }
    pub fn read(&mut self, spec: &Spec) -> Result<Option<Pixels>> {
        validate(spec)?;
        let (changed, pointer) = match &mut self.mode {
            Method::Graphics(g) => (g.frame(&mut self.frame)?, false),
            Method::Duplicate(d) => (d.frame(&mut self.frame)?, d.separate_pointer),
            Method::System(grab) => {
                grab.read_into(spec.bounds.x, spec.bounds.y, &mut self.frame)?;
                (true, true)
            }
        };
        let mut redraw = changed;
        if spec.clicks {
            let held =
                unsafe { GetAsyncKeyState(VK_LBUTTON as _) < 0 || GetAsyncKeyState(VK_RBUTTON as _) < 0 };
            if held && !self.down {
                self.click = Some((Instant::now(), win::cursor()))
            }
            self.down = held;
            if let Some((start, _)) = self.click {
                redraw = true;
                if start.elapsed() > Duration::from_millis(370) {
                    self.click = None
                }
            }
        }
        if !redraw {
            return Ok(None);
        }
        let mut out = self.frame.clone();
        if spec.cursor && pointer {
            draw_cursor(&mut out, spec.bounds)
        }
        if let Some((t, p)) = self.click {
            let r = match spec.source {
                Source::Window { hwnd, .. } => win::rect(hwnd as _),
                _ => spec.bounds,
            };
            if r.contains(p) {
                let x = ((p.x - r.x) as i64 * out.width() as i64 / r.w as i64) as i32;
                let y = ((p.y - r.y) as i64 * out.height() as i64 / r.h as i64) as i32;
                let radius = 10. + t.elapsed().as_secs_f32() * 39.;
                for j in (y - 30).max(0)..(y + 30).min(out.height()) {
                    for i in (x - 30).max(0)..(x + 30).min(out.width()) {
                        if (((i - x) as f32).hypot((j - y) as f32) - radius).abs() < 2. {
                            out.row_mut(j)[i as usize * 4..i as usize * 4 + 4]
                                .copy_from_slice(&[0x35, 0x74, 0xff, 255])
                        }
                    }
                }
            }
        }
        Ok(Some(out))
    }
}
fn draw_cursor(out: &mut Pixels, r: Rect) {
    unsafe {
        let mut cursor = CURSORINFO { cbSize: size_of::<CURSORINFO>() as _, ..Default::default() };
        if GetCursorInfo(&mut cursor) == 0 || cursor.flags & CURSOR_SHOWING == 0 {
            return;
        }
        let mut icon = ICONINFO::default();
        if GetIconInfo(cursor.hCursor, &mut icon) == 0 {
            return;
        }
        let mut bm = BITMAP::default();
        let src = if !icon.hbmColor.is_null() { icon.hbmColor } else { icon.hbmMask };
        GetObjectW(src, size_of::<BITMAP>() as _, (&mut bm as *mut BITMAP).cast());
        if !icon.hbmColor.is_null() {
            DeleteObject(icon.hbmColor);
        }
        if !icon.hbmMask.is_null() {
            DeleteObject(icon.hbmMask);
        }
        let (w, h) = (bm.bmWidth, if icon.hbmColor.is_null() { bm.bmHeight / 2 } else { bm.bmHeight });
        if !(1..=512).contains(&w) || !(1..=512).contains(&h) {
            return;
        }
        let x = cursor.ptScreenPos.x - r.x - icon.xHotspot as i32;
        let y = cursor.ptScreenPos.y - r.y - icon.yHotspot as i32;
        let clip = Rect::new(x, y, w, h).intersect(out.size());
        if clip.empty() {
            return;
        }
        let dc = CreateCompatibleDC(null_mut());
        if dc.is_null() {
            return;
        }
        let desc = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as _,
                biWidth: w,
                biHeight: -h,
                biPlanes: 1,
                biBitCount: 32,
                ..Default::default()
            },
            ..Default::default()
        };
        let mut bits = null_mut();
        let bitmap = CreateDIBSection(dc, &desc, DIB_RGB_COLORS, &mut bits, null_mut(), 0);
        if !bitmap.is_null() && !bits.is_null() {
            let prev = SelectObject(dc, bitmap);
            let data = std::slice::from_raw_parts_mut(bits.cast::<u8>(), (w * h * 4) as usize);
            for j in clip.y..clip.bottom() {
                let offset = ((j - y) * w + clip.x - x) as usize * 4;
                data[offset..offset + clip.w as usize * 4]
                    .copy_from_slice(&out.row(j)[clip.x as usize * 4..clip.right() as usize * 4]);
            }
            DrawIconEx(dc, 0, 0, cursor.hCursor, w, h, 0, null_mut(), DI_NORMAL);
            GdiFlush();
            for j in clip.y..clip.bottom() {
                let offset = ((j - y) * w + clip.x - x) as usize * 4;
                out.row_mut(j)[clip.x as usize * 4..clip.right() as usize * 4]
                    .copy_from_slice(&data[offset..offset + clip.w as usize * 4]);
            }
            SelectObject(dc, prev);
        }
        if !bitmap.is_null() {
            DeleteObject(bitmap);
        }
        DeleteDC(dc);
    }
}
