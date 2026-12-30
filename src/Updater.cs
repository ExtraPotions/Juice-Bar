using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace JuiceBar;

// Manual updater. Contacts GitHub only when the user clicks a button on the About tab: no
// automatic, scheduled or background checks. This is the only file allowed to use the network
// (enforced by scripts/check.ps1). Uses WinHTTP directly to keep the Native AOT exe small.
// The newest version comes from the release page's redirect, not GitHub's API, which allows only
// 60 anonymous requests an hour per IP address.
internal sealed class Updater
{
    public enum Stage { Idle, Checking, UpToDate, Available, Offline, CheckFailed, Downloading, Failed, Unwritable }

    public const string Repo = "ExtraPotions/Juice-Bar";
    public const string ExeAsset = "JuiceBar.exe";
    public const string ShaAsset = "JuiceBar.exe.sha256";
    public const string LatestUrl = "https://github.com/" + Repo + "/releases/latest";
    private const string TagPrefix = "https://github.com/" + Repo + "/releases/tag/";
    private const string DownloadPrefix = "https://github.com/" + Repo + "/releases/download/";
    private const int MaxShaBytes = 4 << 10;
    private const int MaxExeBytes = 64 << 20;

    public readonly record struct Release(Version Version, string Tag)
    {
        public string ExeUrl => DownloadPrefix + Tag + "/" + ExeAsset;
        public string ShaUrl => DownloadPrefix + Tag + "/" + ShaAsset;
    }

    public Stage State { get; private set; }
    public Release? Latest { get; private set; }
    public Action? Changed { get; set; }
    public bool Busy => State is Stage.Checking or Stage.Downloading;

    public static Version Current
    {
        get
        {
            var v = typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string CurrentText => Format(Current);

    public static string Format(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    // Must be awaited from the UI thread; continuations return there.
    public async void Check()
    {
        if (Busy) return;
        Set(Stage.Checking);
        try
        {
            var release = ReleaseFromLocation(await Task.Run(() => Http.RedirectTarget(LatestUrl)));
            if (release is not Release r) { Set(Stage.CheckFailed); return; }
            Latest = r;
            if (!IsNewer(r.Version, Current)) { Set(Stage.UpToDate); return; }
            // Offer only a complete release: its checksum file must be there.
            string sha = await Task.Run(() => Encoding.ASCII.GetString(Http.Get(r.ShaUrl, MaxShaBytes)));
            Set(ParseSha256(sha) is null ? Stage.CheckFailed : Stage.Available);
        }
        catch (Exception e)
        {
            Program.Log($"update check: {e.Message}");
            Set(e is Http.NetworkException ? Stage.Offline : Stage.CheckFailed);
        }
    }

    // Downloads, verifies and swaps in the new exe, then restarts. On success the app exits.
    public async void Install()
    {
        if (Busy || State != Stage.Available || Latest is not Release release) return;
        string? exe = Environment.ProcessPath;
        if (exe is null) { Set(Stage.Failed); return; }
        string dir = Path.GetDirectoryName(exe)!;
        if (!CanWrite(dir)) { Set(Stage.Unwritable); return; }

        Set(Stage.Downloading);
        try
        {
            await Task.Run(() => Apply(exe, release, Http.Get));
        }
        catch (Exception e)
        {
            Program.Log($"update install: {e.Message}");
            Set(e is Http.NetworkException ? Stage.Offline : Stage.Failed);
            return;
        }

        // The new exe waits for this instance to exit (see Program.Main). If it can't be started,
        // keep running: the new version is in place and starts next time.
        try
        {
            Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false, WorkingDirectory = dir });
            Native.PostQuitMessage(0);
        }
        catch (Exception e)
        {
            Program.Log($"update restart: {e.Message}");
            Set(Stage.Failed);
        }
    }

    private void Set(Stage stage)
    {
        State = stage;
        Changed?.Invoke();
    }

    // Fetches the checksum and exe, verifies, stages beside `exe` and swaps it in. On any failure
    // the current exe is left untouched and nothing is left staged. `fetch(url, maxBytes)`.
    public static void Apply(string exe, Release release, Func<string, int, byte[]> fetch)
    {
        string staged = Path.Combine(Path.GetDirectoryName(exe)!, "JuiceBar.new.exe");
        try
        {
            string shaText = Encoding.ASCII.GetString(fetch(release.ShaUrl, MaxShaBytes));
            string expected = ParseSha256(shaText) ?? throw new InvalidDataException("bad checksum file");
            byte[] body = fetch(release.ExeUrl, MaxExeBytes);
            if (!HashMatches(body, expected)) throw new InvalidDataException("checksum mismatch");
            File.WriteAllBytes(staged, body);
            Swap(exe, staged, OldPath(exe));
        }
        finally { TryDelete(staged); }
    }

    public static string OldPath(string exe) => Path.Combine(Path.GetDirectoryName(exe)!, "JuiceBar.old.exe");

    // Runs at startup: removes the previous exe left by an update, and any half-finished download.
    // Right after an update the old process may still be exiting, so retry briefly off the UI thread.
    public static void CleanUp()
    {
        string? exe = Environment.ProcessPath;
        if (exe is null) return;
        string old = OldPath(exe), staged = Path.Combine(Path.GetDirectoryName(exe)!, "JuiceBar.new.exe");
        if (!File.Exists(old) && !File.Exists(staged)) return;
        Task.Run(async () =>
        {
            for (int i = 0; i < 20 && (File.Exists(old) || File.Exists(staged)); i++)
            {
                TryDelete(old);
                TryDelete(staged);
                await Task.Delay(500);
            }
        });
    }

    // Replaces `current` with `staged`, keeping the old copy at `old`. Windows allows renaming
    // a running exe. On any failure the original exe is put back.
    public static void Swap(string current, string staged, string old)
    {
        TryDelete(old);
        File.Move(current, old);
        try { File.Move(staged, current); }
        catch
        {
            try { File.Move(old, current); } catch (Exception e) { Program.Log($"update rollback: {e.Message}"); }
            throw;
        }
    }

    // GitHub answers /releases/latest (never a draft or prerelease) with a redirect to
    // /releases/tag/<tag>. Anything else, or a tag that isn't a plain version, is no release.
    public static Release? ReleaseFromLocation(string? location)
    {
        if (location is null || !Uri.TryCreate(new Uri(LatestUrl), location, out var uri)) return null;
        string url = uri.AbsoluteUri;
        if (!url.StartsWith(TagPrefix, StringComparison.Ordinal)) return null;
        string tag = url[TagPrefix.Length..];
        return ParseVersion(tag) is Version version ? new Release(version, tag) : null;
    }

    public static Version? ParseVersion(string tag)
    {
        string t = tag.Trim();
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        var parts = t.Split('.');
        if (parts.Length is < 2 or > 3) return null;
        var nums = new int[3];
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length is 0 or > 6 || !parts[i].All(char.IsAsciiDigit)) return null;
            nums[i] = int.Parse(parts[i]);
        }
        return new Version(nums[0], nums[1], nums[2]);
    }

    public static bool IsNewer(Version latest, Version current) => latest.CompareTo(current) > 0;

    // Accepts "<hex>" or sha256sum style "<hex>  JuiceBar.exe".
    public static string? ParseSha256(string text)
    {
        var token = text.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (token is null || token.Length != 64 || !token.All(char.IsAsciiHexDigit)) return null;
        return token.ToLowerInvariant();
    }

    public static bool HashMatches(byte[] data, string expectedHex) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(data), Convert.FromHexString(expectedHex));

    private static bool CanWrite(string dir)
    {
        string probe = Path.Combine(dir, $".juicebar-write-{Environment.ProcessId}.tmp");
        try
        {
            File.WriteAllBytes(probe, Array.Empty<byte>());
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // Minimal HTTPS client over WinHTTP; never downgrades to HTTP.
    internal static class Http
    {
        public sealed class NetworkException(string message) : Exception(message);

        private const uint WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY = 4;
        private const uint WINHTTP_FLAG_SECURE = 0x00800000;
        private const uint WINHTTP_QUERY_STATUS_CODE = 19;
        private const uint WINHTTP_QUERY_LOCATION = 33;
        private const uint WINHTTP_QUERY_FLAG_NUMBER = 0x20000000;
        private const uint WINHTTP_OPTION_SECURE_PROTOCOLS = 84;
        private const uint WINHTTP_OPTION_DISABLE_FEATURE = 63;
        private const uint WINHTTP_DISABLE_REDIRECTS = 0x00000002;
        private const uint WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_2 = 0x00000800;
        private const uint WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_3 = 0x00002000;

        [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr WinHttpOpen(string agent, uint accessType, string? proxy, string? bypass, uint flags);
        [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr WinHttpConnect(IntPtr session, string server, ushort port, uint reserved);
        [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr WinHttpOpenRequest(IntPtr connect, string verb, string path, string? version, string? referrer, IntPtr acceptTypes, uint flags);
        [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WinHttpSendRequest(IntPtr request, string? headers, uint headersLength, IntPtr optional, uint optionalLength, uint totalLength, UIntPtr context);
        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpReceiveResponse(IntPtr request, IntPtr reserved);
        [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WinHttpQueryHeaders(IntPtr request, uint infoLevel, string? name, out uint buffer, ref uint bufferLength, IntPtr index);
        [DllImport("winhttp.dll", EntryPoint = "WinHttpQueryHeaders", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WinHttpQueryHeadersText(IntPtr request, uint infoLevel, string? name, IntPtr buffer, ref uint bufferLength, IntPtr index);
        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpQueryDataAvailable(IntPtr request, out uint available);
        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpReadData(IntPtr request, byte[] buffer, uint toRead, out uint read);
        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpSetTimeouts(IntPtr handle, int resolve, int connect, int send, int receive);
        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpSetOption(IntPtr handle, uint option, ref uint buffer, uint length);
        [DllImport("winhttp.dll")]
        private static extern bool WinHttpCloseHandle(IntPtr handle);

        // GET that follows HTTPS redirects (GitHub serves release files from its download host).
        public static byte[] Get(string url, int maxBytes) => Send(url, redirectOnly: false, maxBytes, out _);

        // HEAD that reports where the server redirects (its Location header) instead of following it.
        public static string RedirectTarget(string url)
        {
            Send(url, redirectOnly: true, 0, out string? location);
            return location ?? throw new InvalidDataException("redirect without a location");
        }

        private static byte[] Send(string url, bool redirectOnly, int maxBytes, out string? location)
        {
            var uri = new Uri(url, UriKind.Absolute);
            if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("https only");

            location = null;
            IntPtr session = IntPtr.Zero, connect = IntPtr.Zero, request = IntPtr.Zero;
            try
            {
                session = WinHttpOpen($"JuiceBar/{CurrentText}", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, null, null, 0);
                if (session == IntPtr.Zero) throw Fail("open");
                WinHttpSetTimeouts(session, 10_000, 10_000, 15_000, 30_000);
                uint protocols = WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_2 | WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_3;
                WinHttpSetOption(session, WINHTTP_OPTION_SECURE_PROTOCOLS, ref protocols, sizeof(uint));

                connect = WinHttpConnect(session, uri.Host, (ushort)uri.Port, 0);
                if (connect == IntPtr.Zero) throw Fail("connect");
                request = WinHttpOpenRequest(connect, redirectOnly ? "HEAD" : "GET", uri.PathAndQuery, null, null, IntPtr.Zero, WINHTTP_FLAG_SECURE);
                if (request == IntPtr.Zero) throw Fail("request");
                if (redirectOnly)
                {
                    uint off = WINHTTP_DISABLE_REDIRECTS;
                    if (!WinHttpSetOption(request, WINHTTP_OPTION_DISABLE_FEATURE, ref off, sizeof(uint))) throw Fail("option");
                }

                string? headers = redirectOnly ? null : "Accept: application/octet-stream\r\n";
                if (!WinHttpSendRequest(request, headers, headers is null ? 0 : uint.MaxValue, IntPtr.Zero, 0, 0, UIntPtr.Zero)) throw Fail("send");
                if (!WinHttpReceiveResponse(request, IntPtr.Zero)) throw Fail("receive");

                uint status = 0, len = sizeof(uint);
                if (!WinHttpQueryHeaders(request, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, null, out status, ref len, IntPtr.Zero))
                    throw Fail("status");
                if (redirectOnly)
                {
                    if (status is < 300 or > 399) throw new InvalidDataException($"HTTP {status}");
                    location = HeaderText(request, WINHTTP_QUERY_LOCATION);
                    return [];
                }
                if (status != 200) throw new InvalidDataException($"HTTP {status}");

                using var ms = new MemoryStream();
                var buf = new byte[64 * 1024];
                while (true)
                {
                    if (!WinHttpQueryDataAvailable(request, out uint avail)) throw Fail("read");
                    if (avail == 0) break;
                    while (avail > 0)
                    {
                        uint want = Math.Min(avail, (uint)buf.Length);
                        if (!WinHttpReadData(request, buf, want, out uint read)) throw Fail("read");
                        if (read == 0) break;
                        if (ms.Length + read > maxBytes) throw new InvalidDataException("response too large");
                        ms.Write(buf, 0, (int)read);
                        avail -= read;
                    }
                }
                return ms.ToArray();
            }
            finally
            {
                if (request != IntPtr.Zero) WinHttpCloseHandle(request);
                if (connect != IntPtr.Zero) WinHttpCloseHandle(connect);
                if (session != IntPtr.Zero) WinHttpCloseHandle(session);
            }
        }

        private static string? HeaderText(IntPtr request, uint info)
        {
            uint len = 0;
            WinHttpQueryHeadersText(request, info, null, IntPtr.Zero, ref len, IntPtr.Zero); // asks for the size
            if (len is 0 or > 8192) return null;
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                return WinHttpQueryHeadersText(request, info, null, buf, ref len, IntPtr.Zero) ? Marshal.PtrToStringUni(buf, (int)len / 2) : null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        private static NetworkException Fail(string step) =>
            new($"winhttp {step} failed ({Marshal.GetLastWin32Error()})");
    }
}
