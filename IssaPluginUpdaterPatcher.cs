using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using Mono.Cecil;

namespace MyModUpdater
{
    /// <summary>
    /// BepInEx preloader patcher that checks GitHub Releases for a newer version
    /// of the target mod and downloads it before the game loads.
    ///
    /// Place the compiled DLL in:  BepInEx/patchers/
    /// The mod it updates lives in: BepInEx/plugins/
    /// </summary>
    public static class IssaPluginUpdaterPatcher
    {
        // ─── Configuration ────────────────────────────────────────────────────────

        /// <summary>Your GitHub username or org name.</summary>
        private const string GitHubOwner = "Scusemua";

        /// <summary>The repository that hosts releases for the mod.</summary>
        private const string GitHubRepo = "SuperBattleGolf---IssaPlugin";

        /// <summary>
        /// The exact filename of the mod DLL as it lives in BepInEx/plugins/.
        /// This must match the asset name you upload to GitHub Releases.
        /// </summary>
        private const string ModFileName = "IssaPlugin.dll";

        /// <summary>
        /// How long (in milliseconds) to wait for the GitHub API before giving up.
        /// Keep this short — it runs before the game loads.
        /// </summary>
        private const int TimeoutMs = 8000;

        /// <summary>
        /// Filename of the detached RSA-SHA256 signature file uploaded alongside the mod DLL.
        /// Must be present as a release asset on every GitHub release.
        /// </summary>
        private const string SigFileName = ModFileName + ".sig";

        /// <summary>
        /// RSA-2048 public key in XML format used to verify release signatures.
        /// Run generate_keys.ps1 once to create a key pair, then paste the contents
        /// of public_key.xml here. Keep private_key.xml secret and never commit it.
        /// </summary>
        private const string PublicKeyXml =
            "<RSAKeyValue>" +
            "<Modulus>zSUoHAQLAMT15UZ4XnBNH7boA2LOsl7kIv7TDt9F0/o0gX1GDzJmOa/rnLDbRipk40r2F0IxeGUsIxH/YQNZuPEXX+WaQpdiWpG0XHVl+jSmfRcebk7jWW+GbDpJJ0j5+UETdG4M16EtLnRXIRGDYy+Ob1fx7MGHwDccrYBmAF1ObU2EWFLg9WJx9Cq6pahVBKgYCXY4cathRfbk5BbtnIT+gEsNBkPizl+swXP5TC/pvqYqcLZiO2kS/J8pcC4KLdpWsWcWUKsjeC89XXCkg9s+Kd626BaLjIWwcrPDxZUtViaeiBcTA3t1UgBbkGTwnyGWH7a1QWvtRwlWYHxG8Q==</Modulus>" +
            "<Exponent>AQAB</Exponent>" +
            "</RSAKeyValue>";

        // ─── BepInEx patcher contract ─────────────────────────────────────────────

        /// <summary>
        /// BepInEx calls this to know which DLLs this patcher wants to act on.
        /// We return an empty list because we are NOT patching any game assembly —
        /// we are just using the patcher lifecycle to run code early.
        /// Returning an empty enumerable is the correct approach for side-effect-only patchers.
        /// </summary>
        public static IEnumerable<string> TargetDLLs { get; } = Array.Empty<string>();

        /// <summary>
        /// Called once by BepInEx before any patching or plugin loading occurs.
        /// This is where we do our update check.
        /// </summary>
        public static void Initialize()
        {
            var log = Logger.CreateLogSource("ModUpdater");

            // Fix #1: Unity/Mono defaults to SSL3/TLS1.0; GitHub requires TLS 1.2.
            // Set this before any WebClient usage, outside the try so it's always applied.
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;

            try
            {
                log.LogInfo($"Checking for updates to {ModFileName}...");

                // 1. Resolve paths
                string bepInExRoot  = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                // patchers/ is a sibling of plugins/
                string pluginsDir   = Path.Combine(bepInExRoot, "..", "plugins");
                string modPath      = Path.Combine(pluginsDir, ModFileName);

                // 2. Read the currently installed version (if any)
                Version installedVersion = GetInstalledVersion(modPath, log);

                // 3. Query GitHub Releases API for the latest release
                (Version? latestVersion, string? downloadUrl, string? sigUrl) = GetLatestRelease(log);

                if (latestVersion == null || downloadUrl == null || sigUrl == null)
                {
                    log.LogWarning("Could not retrieve latest release info. Skipping update.");
                    return;
                }

                log.LogInfo($"Installed: {installedVersion}  |  Latest: {latestVersion}");

                // 4. Compare — only update if the remote version is strictly newer
                if (latestVersion <= installedVersion)
                {
                    log.LogInfo("Mod is up to date. No update needed.");
                    return;
                }

                // 5. Download and verify the new DLL
                log.LogInfo($"Newer version found ({latestVersion}). Downloading...");
                DownloadUpdate(downloadUrl, sigUrl, modPath, log);

                log.LogInfo($"✓ {ModFileName} updated to {latestVersion} successfully.");
            }
            catch (Exception ex)
            {
                // Never crash the game over a failed update
                log.LogError($"Update check failed unexpectedly: {ex}");
            }
        }

        /// <summary>Required by the patcher contract; nothing to do here.</summary>
        public static void Patch(AssemblyDefinition assembly) { }

        // ─── Helpers ──────────────────────────────────────────────────────────────

        /// <summary>
        /// Reads the AssemblyVersion from the installed mod DLL without loading it
        /// into the AppDomain (which would lock the file and prevent replacement).
        /// Falls back to 0.0.0.0 if the file doesn't exist yet.
        /// </summary>
        private static Version GetInstalledVersion(string modPath, ManualLogSource log)
        {
            if (!File.Exists(modPath))
            {
                log.LogInfo($"{ModFileName} not found — treating as fresh install.");
                return new Version(0, 0, 0, 0);
            }

            try
            {
                // Use Mono.Cecil to read the version without loading the assembly.
                // This is important — loading it with Assembly.LoadFrom would lock it.
                using var asm = AssemblyDefinition.ReadAssembly(modPath);
                var v = asm.Name.Version;
                return new Version(v.Major, v.Minor, v.Build, v.Revision);
            }
            catch (Exception ex)
            {
                log.LogWarning($"Could not read installed version: {ex.Message}. Assuming 0.0.0.0.");
                return new Version(0, 0, 0, 0);
            }
        }

        /// <summary>
        /// Queries the GitHub Releases API for the latest release.
        ///
        /// Expected release tag format: "v1.2.3" or "1.2.3"
        /// Expected assets: <see cref="ModFileName"/> and <see cref="SigFileName"/>.
        ///
        /// Returns (null, null, null) on any failure so the caller can skip gracefully.
        /// </summary>
        private static (Version? version, string? downloadUrl, string? sigUrl) GetLatestRelease(ManualLogSource log)
        {
            string apiUrl = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases/latest";

            try
            {
                // WebClient is available in .NET 4.x and doesn't need async/await,
                // which keeps this compatible with the limited preloader environment.
                using var wc = new WebClient();

                // GitHub API requires a User-Agent header
                wc.Headers.Add(HttpRequestHeader.UserAgent, "BepInEx-ModUpdater/1.0");
                wc.Headers.Add(HttpRequestHeader.Accept, "application/vnd.github+json");

                // Synchronous download with a timeout via a background thread
                string? json = DownloadStringWithTimeout(wc, apiUrl, TimeoutMs);
                if (json == null)
                {
                    log.LogWarning("GitHub API request timed out.");
                    return (null, null, null);
                }

                // Parse tag_name and the matching assets' browser_download_urls.
                // Using manual parsing to avoid a Json.NET dependency in the patcher.
                string? tagName     = ExtractJsonString(json, "tag_name");
                string? downloadUrl = FindAssetDownloadUrl(json, ModFileName);
                string? sigUrl      = FindAssetDownloadUrl(json, SigFileName);

                if (tagName == null)
                {
                    log.LogWarning("Could not find 'tag_name' in GitHub API response.");
                    return (null, null, null);
                }

                if (downloadUrl == null)
                {
                    log.LogWarning($"No asset named '{ModFileName}' found in the latest release.");
                    return (null, null, null);
                }

                if (sigUrl == null)
                {
                    log.LogWarning($"No asset named '{SigFileName}' found in the latest release.");
                    return (null, null, null);
                }

                // Strip leading 'v' from tag: "v1.2.3" → "1.2.3"
                string versionString = tagName.TrimStart('v', 'V');
                if (!Version.TryParse(versionString, out Version? version))
                {
                    log.LogWarning($"Could not parse version from tag '{tagName}'.");
                    return (null, null, null);
                }

                return (version, downloadUrl, sigUrl);
            }
            catch (Exception ex)
            {
                log.LogWarning($"GitHub API request failed: {ex.Message}");
                return (null, null, null);
            }
        }

        /// <summary>
        /// Downloads the new DLL and its detached signature to temp files, verifies the
        /// signature, then atomically replaces the old DLL only if verification passes.
        /// The old version stays intact until the verified write succeeds.
        /// </summary>
        private static void DownloadUpdate(string downloadUrl, string sigUrl, string modPath, ManualLogSource log)
        {
            string tempDllPath = modPath + ".tmp";
            string tempSigPath = modPath + ".sig.tmp";

            try
            {
                // Download DLL
                using var wc1 = new WebClient();
                wc1.Headers.Add(HttpRequestHeader.UserAgent, "BepInEx-ModUpdater/1.0");
                if (!DownloadFileWithTimeout(wc1, downloadUrl, tempDllPath, TimeoutMs))
                    throw new TimeoutException($"Download of {ModFileName} timed out after {TimeoutMs} ms.");

                // Download signature
                using var wc2 = new WebClient();
                wc2.Headers.Add(HttpRequestHeader.UserAgent, "BepInEx-ModUpdater/1.0");
                if (!DownloadFileWithTimeout(wc2, sigUrl, tempSigPath, TimeoutMs))
                    throw new TimeoutException($"Download of {SigFileName} timed out after {TimeoutMs} ms.");

                // Verify before touching the live file — throws if invalid
                log.LogInfo("Verifying signature...");
                VerifySignature(tempDllPath, tempSigPath);
                log.LogInfo("Signature OK.");

                // Atomic swap — old version stays safe until this point
                if (File.Exists(modPath))
                    File.Delete(modPath);
                File.Move(tempDllPath, modPath);
            }
            catch
            {
                if (File.Exists(tempDllPath)) File.Delete(tempDllPath);
                throw;
            }
            finally
            {
                // Signature temp file is never needed after verification
                if (File.Exists(tempSigPath)) File.Delete(tempSigPath);
            }
        }

        /// <summary>
        /// Verifies an RSA-SHA256 detached signature against a file.
        /// Throws <see cref="InvalidOperationException"/> if verification fails.
        /// </summary>
        private static void VerifySignature(string dllPath, string sigPath)
        {
            byte[] fileBytes = File.ReadAllBytes(dllPath);
            byte[] sigBytes  = File.ReadAllBytes(sigPath);

            using var rsa = new RSACryptoServiceProvider();
            rsa.PersistKeyInCsp = false;
            rsa.FromXmlString(PublicKeyXml);

            using var sha256 = SHA256.Create();
            if (!rsa.VerifyData(fileBytes, sha256, sigBytes))
                throw new InvalidOperationException(
                    $"Signature verification failed for {ModFileName}. " +
                    "The downloaded file may be corrupt or tampered with — update aborted.");
        }

        // ─── Minimal JSON helpers (no external dependency needed) ─────────────────

        /// <summary>
        /// Extracts the string value of a top-level JSON key.
        /// e.g. { "tag_name": "v1.2.3" } → "v1.2.3"
        ///
        /// This is intentionally simple — the GitHub API response is well-structured
        /// and we only need two specific fields. A full JSON parser would require
        /// shipping Newtonsoft.Json in the patchers folder, which is messy.
        /// </summary>
        private static string? ExtractJsonString(string json, string key)
        {
            // Look for:  "key":"value"  or  "key": "value"
            string search = $"\"{key}\"";
            int keyIdx = json.IndexOf(search, StringComparison.Ordinal);
            if (keyIdx < 0) return null;

            int colonIdx = json.IndexOf(':', keyIdx + search.Length);
            if (colonIdx < 0) return null;

            int quoteStart = json.IndexOf('"', colonIdx + 1);
            if (quoteStart < 0) return null;

            int quoteEnd = json.IndexOf('"', quoteStart + 1);
            if (quoteEnd < 0) return null;

            return json.Substring(quoteStart + 1, quoteEnd - quoteStart - 1);
        }

        /// <summary>
        /// Finds the browser_download_url for the asset matching <paramref name="assetName"/>
        /// inside the GitHub releases JSON "assets" array.
        /// </summary>
        private static string? FindAssetDownloadUrl(string json, string assetName)
        {
            // Walk through each "name":"..." occurrence and check if it matches our asset.
            // If it does, the "browser_download_url" immediately follows in the same object.
            int searchFrom = 0;
            while (true)
            {
                int nameIdx = json.IndexOf("\"name\"", searchFrom, StringComparison.Ordinal);
                if (nameIdx < 0) break;

                // Extract this name value
                int colonIdx = json.IndexOf(':', nameIdx + 6);
                if (colonIdx < 0) break;

                int q1 = json.IndexOf('"', colonIdx + 1);
                if (q1 < 0) break;

                int q2 = json.IndexOf('"', q1 + 1);
                if (q2 < 0) break;

                string foundName = json.Substring(q1 + 1, q2 - q1 - 1);

                if (foundName == assetName)
                {
                    // Found our asset — now find browser_download_url nearby
                    // Look ahead within a reasonable window.
                    // The GitHub asset object embeds a full "uploader" user blob (~600-900 chars)
                    // before browser_download_url, so 500 was too small — use 2000.
                    int window = Math.Min(q2 + 2000, json.Length);
                    string slice = json.Substring(q2, window - q2);

                    string? url = ExtractJsonString(slice, "browser_download_url");
                    if (url != null) return url;
                }

                searchFrom = q2 + 1;
            }

            return null;
        }

        /// <summary>
        /// Runs a WebClient.DownloadString on a background thread so we can enforce
        /// a timeout. The preloader runs synchronously, so we do our own timeout gate.
        /// </summary>
        private static string? DownloadStringWithTimeout(WebClient wc, string url, int timeoutMs)
        {
            string? result = null;
            Exception? error = null;

            var thread = new Thread(() =>
            {
                try { result = wc.DownloadString(url); }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            thread.Start();

            bool completed = thread.Join(timeoutMs);

            if (!completed)
            {
                // Fix #4: CancelAsync only works for *Async WebClient methods.
                // Disposing the WebClient closes the underlying socket and unblocks
                // the background thread far more reliably.
                wc.Dispose();
                return null;
            }

            if (error != null)
                throw error;

            return result;
        }

        /// <summary>
        /// Runs a WebClient.DownloadFile on a background thread so we can enforce
        /// a timeout. Returns true if the download completed within the deadline,
        /// false if it timed out (caller should treat that as a failure).
        /// </summary>
        private static bool DownloadFileWithTimeout(WebClient wc, string url, string destPath, int timeoutMs)
        {
            Exception? error = null;

            var thread = new Thread(() =>
            {
                try { wc.DownloadFile(url, destPath); }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            thread.Start();

            bool completed = thread.Join(timeoutMs);

            if (!completed)
            {
                wc.Dispose();
                return false;
            }

            if (error != null)
                throw error;

            return true;
        }
    }
}