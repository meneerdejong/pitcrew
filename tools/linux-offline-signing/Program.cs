using System.Security.Cryptography;
using PitCrewOfflineSigning;

static char[] ReadPassphrase(string message)
{
    if (Console.IsInputRedirected) throw new InvalidOperationException("A terminal is required for the passphrase.");
    Console.Error.Write(message); var chars = new List<char>();
    try
    {
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (chars.Count > 0) chars.RemoveAt(chars.Count - 1); continue; }
            if (!char.IsControl(key.KeyChar))
            {
                if (chars.Count == 1024) throw new InvalidOperationException("Passphrase input is too long.");
                chars.Add(key.KeyChar);
            }
        }
        Console.Error.WriteLine(); return chars.ToArray();
    }
    finally { for (var i = 0; i < chars.Count; i++) chars[i] = '\0'; }
}
static bool Same(char[] a, char[] b) => a.AsSpan().SequenceEqual(b);

try
{
    if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux is required.");
    if (args.Length == 2 && args[0] == "init")
    {
        var a = ReadPassphrase("New passphrase: ");
        try
        {
            var b = ReadPassphrase("Repeat passphrase: ");
            try
            {
                if (!Same(a, b)) throw new ArgumentException("Passphrases do not match.");
                Console.WriteLine("Public key ID: " + OfflineSigner.CreateEncryptedKey(args[1], a));
            }
            finally { Array.Clear(b); }
        }
        finally { Array.Clear(a); }
        return 0;
    }
    if (args.Length == 6 && args[0] == "sign")
    {
        if (!DateTimeOffset.TryParseExact(args[5], "yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var expiry))
            throw new ArgumentException("Expiry must be UTC in yyyy-MM-ddTHH:mm:ssZ format.");
        var password = ReadPassphrase("Passphrase: ");
        try { Console.WriteLine("Public key ID: " + OfflineSigner.Sign(args[1], password, args[2], args[3], args[4], expiry, DateTimeOffset.UtcNow, () => DateTimeOffset.UtcNow)); }
        finally { Array.Clear(password); }
        return 0;
    }
    Console.Error.WriteLine("Usage: init <new-key-directory> | sign <encrypted-key.pem> <package.tar.gz> <new-output-directory> <x.y.z> <UTC-expiry>");
    return 2;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException or InvalidOperationException or FormatException or System.Text.Json.JsonException or PlatformNotSupportedException or KeyNotFoundException or DllNotFoundException or EntryPointNotFoundException)
{
    // A marker write or subsequent directory sync may fail after the marker became visible.
    // Never claim it is absent and never delete a possibly durable destination automatically.
    Console.Error.WriteLine("Offline signing failed (" + error.GetType().Name + "). The destination may be incomplete or contain READY; inspect it before reuse.");
    return 1;
}
