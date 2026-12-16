//! The little of `System.IO.Compression.ZipFile`/`ZipArchive` the server connection uses: writing a bug report as a
//! zip file, and unpacking a downloaded audio pack. Plain zip only (no Zip64, no encryption): an archive over 4 GB
//! or with more than 65,535 files is refused.

use std::fs::{self, File};
use std::io::{self, Read, Seek, SeekFrom, Write};
use std::path::{Component, Path, PathBuf};

use flate2::read::DeflateDecoder;
use flate2::write::DeflateEncoder;
use flate2::{Compression, Crc};

fn invalid(message: &str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, message.to_string())
}

struct Written {
    name: String,
    method: u16,
    crc: u32,
    packed: u32,
    size: u32,
    offset: u32,
}

/// `new ZipArchive(stream, ZipArchiveMode.Create)`.
pub struct ZipWriter<W: Write> {
    out: W,
    position: u32,
    entries: Vec<Written>,
}

// 1 January 1980, midnight: .NET stamps an entry with the time it was made, which nothing reads back.
const DOS_TIME: u16 = 0;
const DOS_DATE: u16 = 0x0021;
/// Bit 11: the name is UTF-8.
const FLAGS: u16 = 0x0800;

impl<W: Write> ZipWriter<W> {
    pub fn new(out: W) -> Self {
        Self { out, position: 0, entries: Vec::new() }
    }

    /// An entry with its whole content: deflated (`CompressionLevel.Optimal`) or stored as it is
    /// (`CompressionLevel.NoCompression`).
    pub fn add(&mut self, name: &str, data: &[u8], compress: bool) -> io::Result<()> {
        let too_big = || invalid("too large for a plain zip file");
        let mut crc = Crc::new();
        crc.update(data);
        let packed = if compress {
            let mut encoder = DeflateEncoder::new(Vec::new(), Compression::default());
            encoder.write_all(data)?;
            encoder.finish()?
        } else {
            data.to_vec()
        };
        let entry = Written {
            name: name.to_string(),
            method: if compress { 8 } else { 0 },
            crc: crc.sum(),
            packed: u32::try_from(packed.len()).map_err(|_| too_big())?,
            size: u32::try_from(data.len()).map_err(|_| too_big())?,
            offset: self.position,
        };
        let mut header = Vec::with_capacity(30 + name.len());
        header.extend_from_slice(&0x0403_4b50u32.to_le_bytes());
        header.extend_from_slice(&20u16.to_le_bytes());
        Self::common(&mut header, &entry);
        header.extend_from_slice(&0u16.to_le_bytes()); // extra field
        header.extend_from_slice(name.as_bytes());
        self.out.write_all(&header)?;
        self.out.write_all(&packed)?;
        let written = header.len() as u64 + packed.len() as u64;
        self.position = u32::try_from(u64::from(self.position) + written).map_err(|_| too_big())?;
        self.entries.push(entry);
        Ok(())
    }

    /// The fields the local header and the central directory share.
    fn common(out: &mut Vec<u8>, entry: &Written) {
        out.extend_from_slice(&FLAGS.to_le_bytes());
        out.extend_from_slice(&entry.method.to_le_bytes());
        out.extend_from_slice(&DOS_TIME.to_le_bytes());
        out.extend_from_slice(&DOS_DATE.to_le_bytes());
        out.extend_from_slice(&entry.crc.to_le_bytes());
        out.extend_from_slice(&entry.packed.to_le_bytes());
        out.extend_from_slice(&entry.size.to_le_bytes());
        out.extend_from_slice(&(entry.name.len() as u16).to_le_bytes());
    }

    /// Writes the directory; the archive is complete after this.
    pub fn finish(mut self) -> io::Result<W> {
        let start = self.position;
        let mut directory = Vec::new();
        for entry in &self.entries {
            directory.extend_from_slice(&0x0201_4b50u32.to_le_bytes());
            directory.extend_from_slice(&20u16.to_le_bytes()); // made by
            directory.extend_from_slice(&20u16.to_le_bytes()); // needed
            Self::common(&mut directory, entry);
            directory.extend_from_slice(&[0u8; 12]); // extra, comment, disk, internal and external attributes
            directory.extend_from_slice(&entry.offset.to_le_bytes());
            directory.extend_from_slice(entry.name.as_bytes());
        }
        let count = u16::try_from(self.entries.len()).map_err(|_| invalid("too many files for a plain zip file"))?;
        let size = directory.len() as u32;
        directory.extend_from_slice(&0x0605_4b50u32.to_le_bytes());
        directory.extend_from_slice(&[0u8; 4]); // disks
        directory.extend_from_slice(&count.to_le_bytes());
        directory.extend_from_slice(&count.to_le_bytes());
        directory.extend_from_slice(&size.to_le_bytes());
        directory.extend_from_slice(&start.to_le_bytes());
        directory.extend_from_slice(&0u16.to_le_bytes()); // comment
        self.out.write_all(&directory)?;
        self.out.flush()?;
        Ok(self.out)
    }
}

fn u16_at(bytes: &[u8], at: usize) -> usize {
    u16::from_le_bytes([bytes[at], bytes[at + 1]]) as usize
}

fn u32_at(bytes: &[u8], at: usize) -> u64 {
    u64::from(u32::from_le_bytes([bytes[at], bytes[at + 1], bytes[at + 2], bytes[at + 3]]))
}

/// `ZipFile.ExtractToDirectory(zip, destination, overwriteFiles: true)`. An entry that would land outside the
/// destination stops the unpacking with an error, as it does there.
pub fn extract_to_directory(zip_path: &Path, destination: &Path) -> io::Result<()> {
    let mut file = File::open(zip_path)?;
    let length = file.metadata()?.len();
    // The end record sits in the last 22 bytes, or before a comment of at most 65,535
    let tail_size = length.min(22 + 65_535);
    file.seek(SeekFrom::Start(length - tail_size))?;
    let mut tail = vec![0u8; tail_size as usize];
    file.read_exact(&mut tail)?;
    let end = (0..=tail.len().saturating_sub(22))
        .rev()
        .find(|at| tail[*at..].starts_with(&0x0605_4b50u32.to_le_bytes()))
        .filter(|_| tail.len() >= 22)
        .ok_or_else(|| invalid("not a zip file"))?;
    let count = u16_at(&tail, end + 10);
    let directory_size = u32_at(&tail, end + 12);
    let directory_start = u32_at(&tail, end + 16);
    if count == 0xFFFF || directory_start == 0xFFFF_FFFF || directory_start + directory_size > length {
        return Err(invalid("a Zip64 or damaged zip file"));
    }
    file.seek(SeekFrom::Start(directory_start))?;
    let mut directory = vec![0u8; directory_size as usize];
    file.read_exact(&mut directory)?;

    fs::create_dir_all(destination)?;
    let mut at = 0;
    for _ in 0..count {
        if at + 46 > directory.len() || u32_at(&directory, at) != 0x0201_4b50 {
            return Err(invalid("a damaged zip directory"));
        }
        let flags = u16_at(&directory, at + 8);
        let method = u16_at(&directory, at + 10);
        let crc = u32_at(&directory, at + 16) as u32;
        let packed = u32_at(&directory, at + 20);
        let size = u32_at(&directory, at + 24);
        let (name_len, extra_len, comment_len) = (u16_at(&directory, at + 28), u16_at(&directory, at + 30), u16_at(&directory, at + 32));
        let offset = u32_at(&directory, at + 42);
        let name_bytes = directory.get(at + 46..at + 46 + name_len).ok_or_else(|| invalid("a damaged zip directory"))?;
        let name = String::from_utf8_lossy(name_bytes).replace('\\', "/");
        at += 46 + name_len + extra_len + comment_len;
        if flags & 1 != 0 {
            return Err(invalid("an encrypted zip entry"));
        }

        let mut target = PathBuf::from(destination);
        for part in Path::new(&name).components() {
            match part {
                Component::Normal(part) => target.push(part),
                Component::CurDir => {}
                _ => return Err(invalid("a zip entry outside the destination folder")),
            }
        }
        if name.ends_with('/') {
            fs::create_dir_all(&target)?;
            continue;
        }
        if let Some(parent) = target.parent() {
            fs::create_dir_all(parent)?;
        }

        // The local header has its own name and extra lengths
        file.seek(SeekFrom::Start(offset))?;
        let mut local = [0u8; 30];
        file.read_exact(&mut local)?;
        if u32_at(&local, 0) != 0x0403_4b50 {
            return Err(invalid("a damaged zip entry"));
        }
        file.seek(SeekFrom::Current((u16_at(&local, 26) + u16_at(&local, 28)) as i64))?;
        let stored = (&mut file).take(packed);
        let mut reader: Box<dyn Read + '_> = match method {
            0 => Box::new(stored),
            8 => Box::new(DeflateDecoder::new(stored)),
            _ => return Err(invalid("a zip entry with an unknown compression")),
        };
        let mut out = File::create(&target)?;
        let mut check = Crc::new();
        let mut buffer = vec![0u8; 81920];
        let mut written = 0u64;
        loop {
            let read = reader.read(&mut buffer)?;
            if read == 0 {
                break;
            }
            written += read as u64;
            if written > size {
                return Err(invalid("a zip entry larger than it says"));
            }
            check.update(&buffer[..read]);
            out.write_all(&buffer[..read])?;
        }
        if written != size || check.sum() != crc {
            return Err(invalid("a damaged zip entry"));
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn written_archives_unpack_again() {
        let folder = std::env::temp_dir().join(format!("pitcrew-zip-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir_all(&folder).unwrap();
        let zip_path = folder.join("a.zip");
        let long = "telemetry ".repeat(2000);
        let mut zip = ZipWriter::new(File::create(&zip_path).unwrap());
        zip.add("report.txt", long.as_bytes(), true).unwrap();
        zip.add("logs/sync.log", "één regel".as_bytes(), true).unwrap();
        zip.add("screenshot.jpg", &[0xFF, 0xD8, 0x00, 0x01], false).unwrap();
        zip.add("empty.txt", b"", true).unwrap();
        zip.finish().unwrap();
        assert!(fs::metadata(&zip_path).unwrap().len() < 2000, "the text is deflated");

        let out = folder.join("out");
        fs::create_dir_all(out.join("logs")).unwrap();
        fs::write(out.join("logs").join("sync.log"), "old").unwrap();
        extract_to_directory(&zip_path, &out).unwrap();
        assert_eq!(fs::read_to_string(out.join("report.txt")).unwrap(), long);
        assert_eq!(fs::read_to_string(out.join("logs").join("sync.log")).unwrap(), "één regel");
        assert_eq!(fs::read(out.join("screenshot.jpg")).unwrap(), [0xFF, 0xD8, 0x00, 0x01]);
        assert_eq!(fs::read(out.join("empty.txt")).unwrap(), b"");

        // An entry that points out of the folder is refused; a file that is no zip too
        let mut evil = ZipWriter::new(File::create(folder.join("evil.zip")).unwrap());
        evil.add("../evil.txt", b"x", false).unwrap();
        evil.finish().unwrap();
        assert!(extract_to_directory(&folder.join("evil.zip"), &out).is_err());
        assert!(!folder.join("evil.txt").exists());
        fs::write(folder.join("none.zip"), b"hello").unwrap();
        assert!(extract_to_directory(&folder.join("none.zip"), &out).is_err());
        let _ = fs::remove_dir_all(&folder);
    }
}
