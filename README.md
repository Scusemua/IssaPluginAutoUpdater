# IssaPluginUpdater

A [BepInEx](https://github.com/BepInEx/BepInEx) preloader patcher that automatically updates **IssaPlugin** before the game loads. On every launch it checks the latest GitHub Release, verifies the download against an RSA-SHA256 signature, and silently replaces the installed DLL if a newer version is available. If anything goes wrong (no internet, bad signature, timeout) it logs a warning and lets the game continue normally.

This is just for fun and represents a big security risk if you use it. (Don't use it.)

---

## How it works

BepInEx runs everything in `BepInEx/patchers/` before any plugins or game assemblies load. This patcher hooks into that lifecycle:

1. Reads the installed `IssaPlugin.dll` version via Mono.Cecil (without loading/locking the file)
2. Calls the GitHub Releases API to find the latest release tag and asset URLs
3. If a newer version exists, downloads `IssaPlugin.dll` and `IssaPlugin.dll.sig`
4. Verifies the RSA-SHA256 signature — aborts and keeps the old file if it fails
5. Atomically swaps the new DLL into `BepInEx/plugins/`

---

## Player installation

1. Drop `IssaPluginUpdater.dll` into `BepInEx/patchers/`
2. Make sure `IssaPlugin.dll` is in `BepInEx/plugins/` (first-time install)
3. Launch the game — updates happen automatically on every launch

```
BepInEx/
  patchers/
    IssaPluginUpdater.dll   ← this patcher
  plugins/
    IssaPlugin.dll          ← kept up to date automatically
```

---

## Developer setup

### Prerequisites

- [.NET SDK](https://dotnet.microsoft.com/download) (any modern version)
- BepInEx 5.x DLLs copied into the `assembly/` folder (see [assembly/](#assembly-folder) below)

### Building

```powershell
dotnet build IssaPluginUpdater.csproj
# or
make
```

Output lands in `bin/`.

### `assembly/` folder

The project references BepInEx DLLs locally. Copy these from your BepInEx installation into `assembly/`:

| File | Source |
|------|--------|
| `BepInEx.dll` | `BepInEx/core/` |
| `BepInEx.Preloader.dll` | `BepInEx/core/` |
| `BepInEx.Harmony.dll` | `BepInEx/core/` |
| `0Harmony.dll` | `BepInEx/core/` |
| `Mono.Cecil.dll` | `BepInEx/core/` |
| `Mono.Cecil.Mdb.dll` | `BepInEx/core/` |
| `Mono.Cecil.Pdb.dll` | `BepInEx/core/` |
| `Mono.Cecil.Rocks.dll` | `BepInEx/core/` |
| `MonoMod.RuntimeDetour.dll` | `BepInEx/core/` |
| `MonoMod.Utils.dll` | `BepInEx/core/` |

These are intentionally excluded from the repository.

---

## Release signing

Downloads are verified with an RSA-2048 / SHA-256 detached signature. Every GitHub Release must include both `IssaPlugin.dll` and `IssaPlugin.dll.sig` as assets.

### One-time key generation

```powershell
.\generate_keys.ps1
```

This writes `private_key.xml` and `public_key.xml` to the project folder. Then:

1. Paste the contents of `public_key.xml` into the `PublicKeyXml` constant in `IssaPluginUpdaterPatcher.cs`
2. Rebuild and redistribute the patcher
3. **Never commit `private_key.xml`** — it is listed in `.gitignore`

### Signing a release

```powershell
.\sign_release.ps1 -DllPath "path\to\IssaPlugin.dll"
```

This produces `IssaPlugin.dll.sig` next to the DLL. Upload both files as release assets.

### Full release checklist

- [ ] Bump `<AssemblyVersion>` in the mod's `.csproj` to match the release tag (e.g. `1.2.0.0` for tag `v1.2.0`)
- [ ] Build `IssaPlugin.dll`
- [ ] Run `sign_release.ps1` to produce `IssaPlugin.dll.sig`
- [ ] Create a GitHub Release with tag `v1.2.0`
- [ ] Attach both `IssaPlugin.dll` and `IssaPlugin.dll.sig` as release assets

---

## Configuration

All tunables are constants at the top of `IssaPluginUpdaterPatcher.cs`:

| Constant | Default | Description |
|----------|---------|-------------|
| `GitHubOwner` | `Scusemua` | GitHub username or org |
| `GitHubRepo` | `SuperBattleGolf---IssaPlugin` | Repository name |
| `ModFileName` | `IssaPlugin.dll` | DLL filename in `plugins/` and on releases |
| `TimeoutMs` | `8000` | Network timeout in milliseconds |
| `PublicKeyXml` | *(placeholder)* | RSA public key — fill in after key generation |

---

## Security model

- The public key is baked into the patcher DLL at build time. An attacker would need to replace the patcher itself (which lives outside the auto-update path) to bypass verification.
- If the `.sig` asset is missing from a release, the update is skipped entirely.
- Downloads go to `.tmp` files; the live DLL is only replaced after signature verification passes.
- All network errors are caught and logged — a failed update never crashes the game.
