using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using PitCrewSharp.Services.Desktop;

internal static class ArchiveHeaderTests
{
    internal static byte[] Inflate(byte[] bytes)
    { using var source = new MemoryStream(bytes); using var gzip = new GZipStream(source, CompressionMode.Decompress); using var output = new MemoryStream(); gzip.CopyTo(output); return output.ToArray(); }
    internal static byte[] Deflate(byte[] bytes)
    { using var output = new MemoryStream(); using (var gzip = new GZipStream(output, CompressionLevel.Fastest, true)) gzip.Write(bytes); return output.ToArray(); }
    internal static void Checksum(byte[] raw, int offset = 0)
    {
        Array.Fill(raw, (byte)' ', offset + 148, 8);
        int sum = 0; for (int i = 0; i < 512; i++) sum += raw[offset + i];
        var field = Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ");
        field.CopyTo(raw, offset + 148);
    }
    internal static byte[] HeaderBomb(char type)
    {
        using var raw = new MemoryStream();
        using (var writer = new TarWriter(raw, leaveOpen: true)) writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "PitCrew/"));
        var header = raw.ToArray()[..512]; header[156] = (byte)type;
        Encoding.ASCII.GetBytes("10000000000\0").CopyTo(header, 124); // 1 GiB, no payload.
        Checksum(header); return Deflate(header);
    }
    internal static void RunBombChild(char type)
    {
        using var source = new MemoryStream(HeaderBomb(type));
        try { LinuxReleaseArchivePolicy.Process(source, "0.0.1", 1024 * 1024, 10, (_, _, _) => { }, true, default); }
        catch (InvalidDataException error) when (error.Message.Contains("Only plain tar", StringComparison.Ordinal))
        { Console.WriteLine("PASS metadata rejected before TarReader allocation"); return; }
        throw new Exception("Dangerous metadata was not rejected at the header boundary");
    }
    internal static async Task<bool> RunBombChildProcess(char type)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(ArchiveHeaderTests).Assembly.Location);
        start.ArgumentList.Add("--tar-header-bomb"); start.ArgumentList.Add(type.ToString());
        start.Environment["DOTNET_GCHeapHardLimit"] = "0x8000000"; // 128 MiB; a bad 1 GiB rent must fail only in this child.
        using var child = Process.Start(start) ?? throw new IOException("Cannot start bounded tar probe");
        try
        {
            var output = child.StandardOutput.ReadToEndAsync(); var error = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return child.ExitCode == 0 && (await output).Contains("PASS metadata rejected", StringComparison.Ordinal) && string.IsNullOrEmpty(await error);
        }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
    }
}
