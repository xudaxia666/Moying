//! 在同一录制时间线上对齐系统声和麦克风。WASAPI 回环在系统静音时可能没有任何
//! 数据包，用同一时钟补齐空白，避免视频和声音在无人播放时逐渐错开。
use crate::encoder::{Encoder, RATE, SECOND};
use anyhow::{ensure, Context, Result};
use recording::Spec;
use std::{collections::VecDeque, ptr::null_mut, sync::OnceLock};
use windows::Win32::{
    Media::{
        Audio::*,
        KernelStreaming::{KSDATAFORMAT_SUBTYPE_PCM, WAVE_FORMAT_EXTENSIBLE},
        Multimedia::KSDATAFORMAT_SUBTYPE_IEEE_FLOAT,
    },
    System::Com::*,
};
use windows_sys::Win32::System::Performance::{QueryPerformanceCounter, QueryPerformanceFrequency};

fn current_time() -> i64 {
    static FREQ: OnceLock<i64> = OnceLock::new();
    let f = *FREQ.get_or_init(|| {
        let mut v = 0;
        unsafe {
            QueryPerformanceFrequency(&mut v);
        }
        v.max(1)
    });
    let mut counter = 0;
    unsafe {
        QueryPerformanceCounter(&mut counter);
    }
    ((counter as i128 * SECOND as i128) / f as i128) as i64
}
#[derive(Clone, Copy)]
struct Format {
    stride: usize,
    channels: usize,
    sample: usize,
    float: bool,
    rate: i64,
}
impl Format {
    unsafe fn parse(format: *const WAVEFORMATEX) -> Result<Self> {
        let f = std::ptr::read_unaligned(format);
        let float = match f.wFormatTag as u32 {
            WAVE_FORMAT_PCM => false,
            3 => true,
            WAVE_FORMAT_EXTENSIBLE if f.cbSize >= 22 => {
                let guid = std::ptr::read_unaligned(std::ptr::addr_of!(
                    (*(format.cast::<WAVEFORMATEXTENSIBLE>())).SubFormat
                ));
                ensure!(
                    guid == KSDATAFORMAT_SUBTYPE_PCM || guid == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT,
                    "音频设备格式不受支持。"
                );
                guid == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
            }
            _ => anyhow::bail!("音频设备格式不受支持。"),
        };
        let value = Self {
            stride: f.nBlockAlign as usize,
            channels: f.nChannels as usize,
            sample: f.wBitsPerSample as usize / 8,
            float,
            rate: f.nSamplesPerSec as i64,
        };
        ensure!(
            value.channels > 0
                && value.channels <= 32
                && value.stride >= value.channels * value.sample
                && (8000..=384000).contains(&value.rate)
                && (float && value.sample == 4 || !float && matches!(value.sample, 2..=4)),
            "无法转换音频设备数据。"
        );
        Ok(value)
    }
    fn scalar(self, data: &[u8]) -> f32 {
        match self.sample {
            2 => i16::from_le_bytes(data[..2].try_into().unwrap()) as f32,
            3 => i16::from_le_bytes([data[1], data[2]]) as f32,
            _ if self.float => (f32::from_le_bytes(data[..4].try_into().unwrap()).clamp(-1., 1.)) * 32767.,
            _ => i16::from_le_bytes([data[2], data[3]]) as f32,
        }
    }
    fn channel(self, buffer: &[u8], frame: usize, ch: usize) -> f32 {
        let i = frame * self.stride + ch.min(self.channels - 1) * self.sample;
        self.scalar(&buffer[i..])
    }
}
struct Input {
    client: IAudioClient,
    reader: IAudioCaptureClient,
    format: Format,
    next: Option<i64>,
}
impl Input {
    fn open(device: &IMMDevice, loopback: bool) -> Result<Self> {
        unsafe {
            let client: IAudioClient = device.Activate(CLSCTX_ALL, None)?;
            let mix = client.GetMixFormat()?;
            let result = Format::parse(mix).and_then(|format| {
                let flags = if loopback { AUDCLNT_STREAMFLAGS_LOOPBACK } else { 0 };
                client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 5_000_000, 0, mix, None)?;
                Ok(format)
            });
            CoTaskMemFree(Some(mix.cast()));
            let format = result?;
            let reader = client.GetService::<IAudioCaptureClient>()?;
            Ok(Self { client, reader, format, next: None })
        }
    }
    fn poll(&mut self, mixer: &mut Mixer, elapsed: i64) -> Result<()> {
        unsafe {
            for _ in 0..120 {
                if self.reader.GetNextPacketSize()? == 0 {
                    break;
                }
                let (mut ptr, mut frames, mut flags, mut stamp) = (null_mut(), 0u32, 0u32, 0u64);
                self.reader.GetBuffer(&mut ptr, &mut frames, &mut flags, None, Some(&mut stamp))?;
                if frames == 0 {
                    break;
                }
                let count = (frames as i64 * RATE + self.format.rate / 2) / self.format.rate;
                // 设备给出 100ns 单位的 QPC 时间。移除暂停时长并合并小于 2ms 的时钟抖动。
                let now = current_time();
                let estimate = elapsed.saturating_sub(now.saturating_sub(stamp as i64));
                let mut at = if stamp == 0
                    || flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR.0 as u32 != 0
                    || estimate.abs_diff(elapsed) > SECOND as u64 * 2
                {
                    self.next.unwrap_or(elapsed * RATE / SECOND - count)
                } else {
                    estimate * RATE / SECOND
                };
                if let Some(expected) = self.next {
                    if expected.abs_diff(at) <= 96 {
                        at = expected
                    }
                }
                self.next = Some(at + count);
                if flags & AUDCLNT_BUFFERFLAGS_SILENT.0 as u32 == 0 && !ptr.is_null() {
                    let data = std::slice::from_raw_parts(ptr, frames as usize * self.format.stride);
                    mixer.add(data, self.format, at, count);
                }
                self.reader.ReleaseBuffer(frames)?;
            }
        }
        Ok(())
    }
}
impl Drop for Input {
    fn drop(&mut self) {
        let _ = unsafe { self.client.Stop() };
    }
}
#[derive(Default)]
struct Mixer {
    pending: VecDeque<[i32; 2]>,
    written: i64,
}
impl Mixer {
    fn add(&mut self, data: &[u8], format: Format, first: i64, count: i64) {
        let frames = data.len() / format.stride;
        if frames == 0 {
            return;
        }
        for i in 0..count {
            let index = first + i - self.written;
            if !(0..RATE * 2).contains(&index) {
                continue;
            }
            if self.pending.len() <= index as usize {
                self.pending.resize(index as usize + 1, [0, 0])
            }
            let source = i * format.rate;
            let a = ((source / RATE) as usize).min(frames - 1);
            let b = (a + 1).min(frames - 1);
            let t = (source % RATE) as f32 / RATE as f32;
            for (channel, output) in self.pending[index as usize].iter_mut().enumerate() {
                let sample =
                    format.channel(data, a, channel) * (1. - t) + format.channel(data, b, channel) * t;
                *output += sample.round() as i32
            }
        }
    }
    fn take(&mut self, n: usize) -> Vec<[i16; 2]> {
        let mut result = Vec::with_capacity(n);
        for _ in 0..n {
            let v = self.pending.pop_front().unwrap_or_default();
            result.push(v.map(|n| n.clamp(i16::MIN as i32, i16::MAX as i32) as i16))
        }
        self.written += n as i64;
        result
    }
}
#[derive(Default)]
pub struct Sound {
    inputs: Vec<Input>,
    mix: Mixer,
}
impl Sound {
    pub fn open(spec: &Spec) -> Result<Self> {
        let mut sound = Self::default();
        if !spec.audio() {
            return Ok(sound);
        }
        unsafe {
            let enumerator: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
            if spec.speaker {
                let output = enumerator
                    .GetDefaultAudioEndpoint(eRender, eConsole)
                    .context("没有可用的播放设备。可在工具条关闭系统声后重试。")?;
                sound
                    .inputs
                    .push(Input::open(&output, true).context("无法打开系统声音，请检查默认播放设备。")?)
            }
            if spec.mic {
                let mic = enumerator
                    .GetDefaultAudioEndpoint(eCapture, eConsole)
                    .context("没有可用的麦克风。可在工具条关闭麦克风后重试。")?;
                sound
                    .inputs
                    .push(Input::open(&mic, false).context("无法打开麦克风，请检查设备和麦克风权限。")?)
            }
        }
        Ok(sound)
    }
    pub fn start(&mut self) -> Result<()> {
        for input in &mut self.inputs {
            input.next = None;
            unsafe { input.client.Start()? }
        }
        Ok(())
    }
    pub fn pause(&mut self) -> Result<()> {
        for input in &self.inputs {
            unsafe {
                input.client.Stop()?;
                input.client.Reset()?
            }
        }
        self.mix.pending.clear();
        Ok(())
    }
    pub fn tick(&mut self, elapsed: i64, finish: bool, writer: &Encoder) -> Result<()> {
        if self.inputs.is_empty() {
            return Ok(());
        }
        for input in &mut self.inputs {
            input.poll(&mut self.mix, elapsed).context("音频设备已断开或停止响应。")?
        }
        let until = (elapsed - if finish { 0 } else { 800_000 }).max(0) * RATE / SECOND;
        while self.mix.written < until {
            let n = until - self.mix.written;
            if n < 960 && !finish {
                break;
            }
            let first = self.mix.written;
            let samples = self.mix.take(n.min(4096) as usize);
            writer.sound(&samples, first)?;
        }
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn mix_channels_latency_silence_and_saturation() {
        let mut mix = Mixer::default();
        let mono = Format { stride: 2, channels: 1, sample: 2, float: false, rate: 24000 };
        let inputs = [0i16, 1000, 23000, 0].into_iter().flat_map(i16::to_le_bytes).collect::<Vec<_>>();
        mix.add(&inputs, mono, 3, 8);
        mix.add(&inputs, mono, 3, 8);
        let samples = mix.take(16);
        assert_eq!(samples[1], [0, 0]);
        assert_eq!(samples[4], [1000, 1000]);
        assert_eq!(samples[7], [32767, 32767]);
        assert_eq!(samples[14], [0, 0]);
        mix.add(&inputs, mono, 2, 8);
        assert_eq!(mix.take(1), vec![[0, 0]]);
    }
}
