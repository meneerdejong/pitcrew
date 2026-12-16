//! Decode the formats accepted by the configurable speech providers, never opening an audio endpoint.
use miniaudio_sys as ma;
use std::io::Cursor;
pub fn pcm(rate: u32, samples: impl IntoIterator<Item = i16>) -> Result<Vec<u8>, String> {
    let mut buffer = Cursor::new(Vec::new());
    let mut writer = hound::WavWriter::new(
        &mut buffer,
        hound::WavSpec {
            channels: 1,
            sample_rate: rate,
            bits_per_sample: 16,
            sample_format: hound::SampleFormat::Int,
        },
    )
    .map_err(|e| e.to_string())?;
    for v in samples {
        writer.write_sample(v).map_err(|e| e.to_string())?;
    }
    writer.finalize().map_err(|e| e.to_string())?;
    Ok(buffer.into_inner())
}
pub fn wav(mut data: Vec<u8>) -> Result<Vec<u8>, String> {
    let error = || crate::phrases::L::get("tts.no_audio_received");
    if data.starts_with(b"RIFF") && data.get(8..12) == Some(b"WAVE") {
        let size = data.len();
        data[4..8].copy_from_slice(&((size - 8) as u32).to_le_bytes());
        let mut i = 12;
        while i + 8 <= size {
            let n = u32::from_le_bytes(data[i + 4..i + 8].try_into().unwrap()) as usize;
            if &data[i..i + 4] == b"data" {
                if n > size - i - 8 || n == 0 {
                    data[i + 4..i + 8].copy_from_slice(&((size - i - 8) as u32).to_le_bytes());
                }
                break;
            }
            if n > size - i - 8 {
                return Err(error());
            }
            i += 8 + n + (n % 2);
        }
        let reader = hound::WavReader::new(Cursor::new(&data)).map_err(|_| error())?;
        if reader.duration() == 0 || reader.spec().channels == 0 || reader.spec().sample_rate == 0 {
            return Err(error());
        }
        return Ok(data);
    }
    if !data.starts_with(b"ID3") && !(data.len() > 3 && data[0] == 255 && data[1] & 224 == 224) {
        return Err(error());
    }
    // Decode at a fixed mono rate in bounded chunks (at most five minutes for a single coach line).
    let c = unsafe { ma::ma_decoder_config_init(ma::ma_format_s16, 1, 24_000) };
    let mut d = Box::<ma::ma_decoder>::new_uninit();
    if unsafe {
        ma::ma_decoder_init_memory_mp3(data.as_ptr().cast(), data.len(), &c, d.as_mut_ptr())
    } != 0
    {
        return Err(error());
    }
    let mut output = Vec::new();
    let mut buf = [0i16; 4096];
    let cap = 24_000 * 300;
    loop {
        let n = unsafe {
            ma::ma_decoder_read_pcm_frames(
                d.as_mut_ptr(),
                buf.as_mut_ptr().cast(),
                buf.len() as u64,
            )
        } as usize;
        if n == 0 || output.len() + n > cap {
            if n != 0 {
                output.clear();
            }
            break;
        }
        output.extend_from_slice(&buf[..n]);
    }
    unsafe {
        ma::ma_decoder_uninit(d.as_mut_ptr());
    }
    if output.is_empty() {
        return Err(error());
    }
    pcm(24_000, output)
}
