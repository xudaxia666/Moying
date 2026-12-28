//! 录制设备和编码在工作进程中创建。只在流完成封装、落盘并关闭后发布最终文件。
use anyhow::{ensure, Context, Result};
use platform::{wide, Pixels};
use std::{
    fs,
    path::{Path, PathBuf},
    ptr::null_mut,
};
use windows::{core::PCWSTR, Win32::Media::MediaFoundation::*};
use windows_sys::Win32::{Security::Cryptography::*, Storage::FileSystem::MoveFileW};
use yuv::{
    bgra_to_yuv_nv12, BufferStoreMut::Borrowed, YuvBiPlanarImageMut, YuvConversionMode, YuvRange,
    YuvStandardMatrix,
};
pub const SECOND: i64 = 10_000_000;
pub const RATE: i64 = 48_000;
pub struct Media;
impl Media {
    pub fn startup() -> Result<Self> {
        unsafe {
            MFStartup(MF_VERSION, MFSTARTUP_FULL)
                .context("媒体功能不可用，Windows N/KN 版请检查媒体功能包。")?
        }
        Ok(Self)
    }
}
impl Drop for Media {
    fn drop(&mut self) {
        let _ = unsafe { MFShutdown() };
    }
}

fn pair(a: u32, b: u32) -> u64 {
    ((a as u64) << 32) | (b as u64)
}
unsafe fn video_type(w: u32, h: u32, fps: u32, encoded: bool) -> Result<IMFMediaType> {
    let ty = MFCreateMediaType()?;
    ty.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)?;
    ty.SetGUID(&MF_MT_SUBTYPE, if encoded { &MFVideoFormat_H264 } else { &MFVideoFormat_NV12 })?;
    ty.SetUINT64(&MF_MT_FRAME_SIZE, pair(w, h))?;
    ty.SetUINT64(&MF_MT_FRAME_RATE, pair(fps, 1))?;
    ty.SetUINT64(&MF_MT_PIXEL_ASPECT_RATIO, pair(1, 1))?;
    ty.SetUINT32(&MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive.0 as u32)?;
    ty.SetUINT32(&MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709.0 as u32)?;
    ty.SetUINT32(&MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235.0 as u32)?;
    if encoded {
        ty.SetUINT32(&MF_MT_AVG_BITRATE, if fps == 60 { 14_000_000 } else { 8_000_000 })?;
        ty.SetUINT32(&MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main.0 as u32)?;
    } else {
        ty.SetUINT32(&MF_MT_DEFAULT_STRIDE, w)?;
        ty.SetUINT32(&MF_MT_SAMPLE_SIZE, w * h * 3 / 2)?;
        ty.SetUINT32(&MF_MT_ALL_SAMPLES_INDEPENDENT, 1)?;
    }
    Ok(ty)
}
unsafe fn audio_type(encoded: bool) -> Result<IMFMediaType> {
    let ty = MFCreateMediaType()?;
    ty.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Audio)?;
    ty.SetGUID(&MF_MT_SUBTYPE, if encoded { &MFAudioFormat_AAC } else { &MFAudioFormat_PCM })?;
    ty.SetUINT32(&MF_MT_AUDIO_BITS_PER_SAMPLE, 16)?;
    ty.SetUINT32(&MF_MT_AUDIO_SAMPLES_PER_SECOND, RATE as u32)?;
    ty.SetUINT32(&MF_MT_AUDIO_NUM_CHANNELS, 2)?;
    if encoded {
        ty.SetUINT32(&MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 16_000)?;
        ty.SetUINT32(&MF_MT_AAC_PAYLOAD_TYPE, 0)?;
        ty.SetUINT32(&MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29)?;
    } else {
        ty.SetUINT32(&MF_MT_AUDIO_BLOCK_ALIGNMENT, 4)?;
        ty.SetUINT32(&MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 4 * RATE as u32)?;
        ty.SetUINT32(&MF_MT_ALL_SAMPLES_INDEPENDENT, 1)?;
    }
    Ok(ty)
}

struct Output {
    tmp: PathBuf,
    final_path: PathBuf,
    owned: bool,
}
impl Output {
    fn create(dir: &Path) -> Result<(Self, IMFByteStream)> {
        let mut nonce = [0u8; 6];
        ensure!(
            unsafe {
                BCryptGenRandom(
                    null_mut(),
                    nonce.as_mut_ptr(),
                    nonce.len() as u32,
                    BCRYPT_USE_SYSTEM_PREFERRED_RNG,
                )
            } == 0,
            "无法分配文件名。"
        );
        let suffix = platform::storage::hex(&nonce);
        let stem = format!("录屏_{}_{}", chrono::Local::now().format("%Y%m%d_%H%M%S_%3f"), suffix);
        let tmp = dir.join(format!("{stem}.recording.mp4"));
        let final_path = dir.join(format!("{stem}.mp4"));
        let stream = unsafe {
            MFCreateFile(
                MF_ACCESSMODE_WRITE,
                MF_OPENMODE_FAIL_IF_EXIST,
                MF_FILEFLAGS_NONE,
                PCWSTR(wide(&tmp).as_ptr()),
            )
        }
        .context("无法在目标目录创建录像。")?;
        Ok((Self { tmp, final_path, owned: true }, stream))
    }
    fn publish(mut self) -> Result<PathBuf> {
        ensure!(self.tmp.metadata()?.len() > 0, "没有生成有效的媒体文件。");
        if unsafe { MoveFileW(wide(&self.tmp).as_ptr(), wide(&self.final_path).as_ptr()) } == 0 {
            self.owned = false;
            anyhow::bail!("视频已封装，但未能发布文件，请在录屏目录检查临时 MP4。")
        }
        self.owned = false;
        Ok(self.final_path.clone())
    }
}
impl Drop for Output {
    fn drop(&mut self) {
        if self.owned && self.tmp.metadata().is_ok_and(|m| m.len() == 0) {
            let _ = fs::remove_file(&self.tmp);
        }
    }
}

pub struct Encoder {
    writer: IMFSinkWriter,
    stream: IMFByteStream,
    file: Output,
    video: u32,
    audio: Option<u32>,
    w: u32,
    h: u32,
    last_video: i64,
}
impl Encoder {
    pub fn new(dir: &Path, w: u32, h: u32, fps: u32, sound: bool) -> Result<Self> {
        ensure!(w.is_multiple_of(2) && h.is_multiple_of(2) && w >= 16 && h >= 16, "编码尺寸无效。");
        unsafe {
            let (file, stream) = Output::create(dir)?;
            let mut attrs = None;
            MFCreateAttributes(&mut attrs, 5)?;
            let attrs = attrs.unwrap();
            attrs.SetGUID(&MF_TRANSCODE_CONTAINERTYPE, &MFTranscodeContainerType_MPEG4)?;
            attrs.SetUINT32(&MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1)?;
            attrs.SetUINT32(&MF_SINK_WRITER_DISABLE_THROTTLING, 1)?;
            let writer = MFCreateSinkWriterFromURL(PCWSTR(wide(&file.tmp).as_ptr()), &stream, &attrs)
                .context("无法初始化 MP4 封装器。")?;
            let video = writer.AddStream(&video_type(w, h, fps, true)?)?;
            let audio = if sound { Some(writer.AddStream(&audio_type(true)?)?) } else { None };
            writer
                .SetInputMediaType(video, &video_type(w, h, fps, false)?, None)
                .context("H.264 编码器不支持当前分辨率或帧率。")?;
            if let Some(id) = audio {
                writer.SetInputMediaType(id, &audio_type(false)?, None).context("无法初始化 AAC 编码器。")?
            }
            writer.BeginWriting().context("无法开始写入 MP4。")?;
            Ok(Self { writer, stream, file, video, audio, w, h, last_video: -1 })
        }
    }
    pub fn frame(&mut self, pixels: &Pixels, pts: i64, duration: i64) -> Result<()> {
        let (w, h) = (self.w, self.h);
        ensure!(
            pixels.width() >= w as i32
                && pixels.height() >= h as i32
                && pts > self.last_video
                && duration > 0,
            "帧大小或时间戳异常。"
        );
        sample(&self.writer, self.video, pts, duration, w * h * 3 / 2, |raw| {
            let (y, uv) = raw.split_at_mut((w * h) as usize);
            let mut target = YuvBiPlanarImageMut {
                y_plane: Borrowed(y),
                uv_plane: Borrowed(uv),
                y_stride: w,
                uv_stride: w,
                width: w,
                height: h,
            };
            bgra_to_yuv_nv12(
                &mut target,
                &pixels.bytes()[..pixels.stride() as usize * h as usize],
                pixels.stride(),
                YuvRange::Limited,
                YuvStandardMatrix::Bt709,
                YuvConversionMode::Balanced,
            )
            .context("无法转换录像颜色。")
        })?;
        self.last_video = pts;
        Ok(())
    }
    pub fn sound(&self, pcm: &[[i16; 2]], first: i64) -> Result<()> {
        let Some(track) = self.audio else { return Ok(()) };
        if pcm.is_empty() {
            return Ok(());
        }
        let pts = first * SECOND / RATE;
        let end = (first + pcm.len() as i64) * SECOND / RATE;
        sample(&self.writer, track, pts, end - pts, (pcm.len() * 4) as u32, |buf| {
            for (to, src) in buf.as_chunks_mut::<4>().0.iter_mut().zip(pcm) {
                to[..2].copy_from_slice(&src[0].to_le_bytes());
                to[2..].copy_from_slice(&src[1].to_le_bytes())
            }
            Ok(())
        })
    }
    pub fn temporary_path(&self) -> PathBuf {
        self.file.tmp.clone()
    }
    pub fn finish(self) -> Result<PathBuf> {
        ensure!(self.last_video >= 0, "尚未收到录制帧。");
        unsafe {
            self.writer.Finalize().context("视频封装未完成。")?;
            drop(self.writer);
            // Finalize 可能已经关闭底层流。释放句柄后再由文件系统原子更名。
            let _ = self.stream.Close();
            drop(self.stream);
        }
        self.file.publish()
    }
}
fn sample(
    writer: &IMFSinkWriter,
    index: u32,
    pts: i64,
    duration: i64,
    len: u32,
    fill: impl FnOnce(&mut [u8]) -> Result<()>,
) -> Result<()> {
    unsafe {
        let memory = MFCreateMemoryBuffer(len)?;
        let mut ptr = null_mut();
        memory.Lock(&mut ptr, None, None)?;
        let result = fill(std::slice::from_raw_parts_mut(ptr, len as usize));
        memory.Unlock()?;
        result?;
        memory.SetCurrentLength(len)?;
        let sample = MFCreateSample()?;
        sample.AddBuffer(&memory)?;
        sample.SetSampleTime(pts)?;
        sample.SetSampleDuration(duration)?;
        writer.WriteSample(index, &sample).context("写入录制数据失败，请检查编码器和磁盘空间。")?;
    }
    Ok(())
}
