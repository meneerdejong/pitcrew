#if DEBUG
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    // Actual signed services and routed Avalonia controls, with ephemeral keys and fake HTTP only.
    private async Task SmokeLinuxSignedUpdateAsync(Action<string, bool> check)
    {
        if (!_host.OfflineMode || Program.SmokeRoot == null || Program.Option("--smoke-test") == null)
            throw new InvalidOperationException("The signed update fixture requires an isolated offline smoke host.");
        Navigate("settings");
        var page = _pages["settings"];
        var checkButton = FindNamed(page, "linux_signed_update_check") as Button;
        var downloadButton = FindNamed(page, "linux_signed_update_download") as Button;
        var status = FindNamed(page, "linux_signed_update_status") as TextBlock;
        var downloadStatus = FindNamed(page, "linux_signed_update_download_status") as TextBlock;
        if (checkButton == null || downloadButton == null || status == null || downloadStatus == null)
        { check("linux_signed_controls_exist", false); return; }

        var directory = Path.Combine(Program.SmokeRoot, "signed-update-fixture"); Directory.CreateDirectory(directory);
        var package = Encoding.UTF8.GetBytes("Synthetic signed smoke package, never executed.\n");
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = signer.ExportSubjectPublicKeyInfo();
        var keyId = Convert.ToHexStringLower(SHA256.HashData(spki));
        var trusted = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        byte[] Envelope(string version)
        {
            var metadata = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(package)), size = package.Length,
                expires = now.AddMinutes(10).ToUnixTimeSeconds(), keyId });
            var signature = signer.SignData(metadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return JsonSerializer.SerializeToUtf8Bytes(new { metadata = Convert.ToBase64String(metadata), signature = Convert.ToBase64String(signature) });
        }
        var currentVersion = PitCrewSharp.Services.Desktop.LinuxUpdateCheck.CurrentVersion();
        var body = Envelope("9.0.1");
        int channelRequests = 0, packageRequests = 0, checksFinished = 0, downloadsFinished = 0, pickerCalls = 0, unsignedRequests = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closingWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closingRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var profileWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var profileRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousUnsignedTransport = _linuxUpdateTestTransport;
        _linuxUpdateTestTransport = () => new SignedSmokeWire([], () => Interlocked.Increment(ref unsignedRequests));
        _signedLinuxSmokeFakes = new SignedLinuxSmokeFakes(
            () => trusted, () => now,
            () => new SignedSmokeWire(body, () => Interlocked.Increment(ref channelRequests),
                () => channelRequests == 5 ? (profileWaiting, profileRelease) : null),
            () => new SignedSmokeWire(package, () => Interlocked.Increment(ref packageRequests),
                () => packageRequests switch { 2 => (waiting, release), 3 => (closingWaiting, closingRelease), _ => null }),
            _ => { pickerCalls++; return Task.FromResult<string?>(directory); },
            () => checksFinished++, () => downloadsFinished++);
        async Task<bool> Until(Func<bool> predicate)
        { for (int i = 0; i < 250 && !predicate(); i++) await Task.Delay(20); return predicate(); }
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        try
        {
            _refreshSignedLinuxUpdates?.Invoke();
            var visible = await Until(() => checkButton.IsEffectivelyVisible);
            Click(checkButton); await Task.Delay(50); // Routed directly even though the button is disabled.
            check("linux_signed_empty_pinset_disables_check_and_network", visible && !checkButton.IsEnabled && !downloadButton.IsVisible &&
                status.Text == L.Get("ui.linux.signed_no_key") && channelRequests == 0 && packageRequests == 0);

            trusted[keyId] = spki; _refreshSignedLinuxUpdates?.Invoke(); Click(checkButton);
            var ready = await Until(() => checksFinished == 1 && downloadButton.IsVisible);
            check("linux_signed_real_channel_accepts_fixture", ready && channelRequests == 1 && checkButton.IsEnabled &&
                status.Text == L.Get("ui.linux.signed_available", "9.0.1"));
            Click(downloadButton);
            var complete = await Until(() => downloadsFinished == 1);
            var destination = Path.Combine(directory, "PitCrew-9.0.1-linux-x64.tar.gz");
            check("linux_signed_real_download_saves_exact_bytes", complete && packageRequests == 1 && pickerCalls == 1 &&
                File.Exists(destination) && File.ReadAllBytes(destination).SequenceEqual(package) &&
                downloadStatus.Text == L.Get("ui.linux.signed_downloaded", destination));
            File.Delete(destination);

            Click(checkButton);
            var secondReady = await Until(() => checksFinished == 2 && downloadButton.IsVisible);
            Click(downloadButton);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            trusted.Clear(); release.TrySetResult();
            var revoked = await Until(() => downloadsFinished == 2);
            check("linux_signed_revocation_during_download_prevents_save", secondReady && revoked && packageRequests == 2 &&
                !File.Exists(destination) && !Directory.EnumerateFileSystemEntries(directory).Any() && status.Text == L.Get("ui.linux.signed_no_key"));

            trusted[keyId] = spki; body = Envelope(currentVersion); _refreshSignedLinuxUpdates?.Invoke(); Click(checkButton);
            var sameVersion = await Until(() => checksFinished == 3);
            check("linux_signed_null_is_unknown_not_current", sameVersion && status.Text == L.Get("ui.linux.signed_unknown") &&
                !downloadButton.IsVisible && channelRequests == 3 && unsignedRequests == 0);

            body = Envelope("9.0.1"); Click(checkButton);
            var closeReady = await Until(() => checksFinished == 4 && downloadButton.IsVisible);
            Click(downloadButton); await closingWaiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var drained = _linuxUpdatePublicationGate.BeginCloseAsync();
            foreach (var scope in _linuxUpdateScopes.ToArray()) scope.Cancel();
            await drained; _linuxUpdatePublicationGate.ResumeAfterFailedClose();
            var closeFinished = await Until(() => downloadsFinished == 3);
            check("linux_signed_close_attempt_cancels_download", closeReady && closeFinished && packageRequests == 3 &&
                !File.Exists(destination) && !Directory.EnumerateFileSystemEntries(directory).Any() && downloadStatus.Text == "");

            Click(checkButton); await profileWaiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var previousProfile = _host.ProfileToken;
            await _host.LogoutAsync(); RefreshProfile();
            var profileFinished = await Until(() => checksFinished == 5);
            check("linux_signed_profile_switch_rejects_pending_check", profileFinished && previousProfile.IsCancellationRequested &&
                !downloadButton.IsVisible && status.Text == "" && unsignedRequests == 0);
        }
        finally
        {
            release.TrySetResult(); closingRelease.TrySetResult(); profileRelease.TrySetResult();
            _linuxUpdatePublicationGate.ResumeAfterFailedClose(); _signedLinuxSmokeFakes = null; _linuxUpdateTestTransport = previousUnsignedTransport;
            _refreshSignedLinuxUpdates?.Invoke();
        }
    }

    private sealed class SignedSmokeWire(byte[] data, Action requested,
        Func<(TaskCompletionSource Waiting, TaskCompletionSource Release)?>? delayed = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            requested();
            var gate = delayed?.Invoke();
            HttpContent content = gate.HasValue ? new StreamContent(new SignedSmokeStream(data, gate.Value.Waiting, gate.Value.Release)) : new ByteArrayContent(data);
            content.Headers.ContentLength = data.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
        }
    }

    private sealed class SignedSmokeStream(byte[] data, TaskCompletionSource waiting, TaskCompletionSource release) : Stream
    {
        private bool _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent) { _sent = true; data.AsMemory().CopyTo(buffer); return data.Length; }
            waiting.TrySetResult(); await release.Task.WaitAsync(cancellationToken); return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
#endif
