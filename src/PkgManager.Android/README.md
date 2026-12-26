# Native Android PS4 PKG Manager

This is the native .NET for Android frontend. It targets Android 8+ and the
`arm64-v8a` ABI, uses an in-app filesystem browser for new selections, and
reuses the included OrbisExtract core and LibOrbisPkg source.

## Current features

- Dashboard, Open PKG, Package Information, PKG Browser, Extract, Direct Installer,
  Build Game, Build Update, Merge, and Settings screens
- Swipe navigation between sections and a menu button for the section list
- Built-in file browser for PKG files, extracted folders, merge inputs, GP4
  workspaces, and output folders; new selections do not launch Android's file
  picker / Storage Access Framework UI
- File browser folder navigation, search within the current folder, storage
  root navigation, PKG-only file filtering, and file size display
- Android 11+ All files access request (`MANAGE_EXTERNAL_STORAGE`); Android
  8–9 use legacy read/write storage permissions. Android 10 remains subject to
  scoped-storage restrictions because this app targets a modern Android API.
- Refreshed dark card-based UI, rounded action buttons and consistent input styling across app sections
- Detailed PKG metadata inspection: key header fields, every readable PARAM.SFO field, correctly formatted minimum firmware, SDK version from PUBTOOLINFO, and embedded ICON0.PNG artwork
- A separate Backport Studio with a deep executable audit, a constrained
  plain-ELF base-game builder, and a first/cumulative update builder linked to
  a selected matching base-game PKG
- A checkbox-based PKG contents browser: every file and folder has a selection
  box; selecting a folder selects all files beneath it; tapping a folder enters
  it; tapping a file extracts a temporary copy and opens Android's app chooser
- Extract one or multiple selected PKG files/folders to a chosen folder
- Extraction progress, cancellation, and error reporting
- Direct Package Installer using the GoldHEN/Mira BinLoader payload connection
  and a local HTTP server for the selected PKG; RPI and FTP are not used
- Rebuild from extracted base game (`CATEGORY=gd`) and update (`CATEGORY=gp`)
  folders or a GP4 workspace
- Merge extracted base game + update (+ optional DLC) into a new base-game PKG
- The original PKG and selected source files are read-only during inspection,
  extraction, and rebuilding

## File handling and user paths

The built-in file browser returns direct filesystem paths. The app writes only
into a folder explicitly selected by the user. It does **not** create a fixed
`/storage/.../PS4PKGManager` or similar workspace, does not move source files,
and does not silently redirect output to a predetermined folder.

Temporary PKG copies and rebuild intermediates stay in the app's private cache
and are removed after the operation. Output files are written to the selected
folder through a temporary sibling file and renamed only after the write
finishes. Existing output files are not overwritten.

Previously saved SAF `content://` selections remain readable for compatibility
with older app state. New file and folder selections use the in-app browser.

## Storage permission

On Android 11 (API 30) and later, direct browsing of shared storage requires the
user to grant **All files access** in Android Settings. The app asks for this
permission at first launch and offers a shortcut in Settings. The permission is
not granted automatically; the user can decline it and grant it later.

The permission allows broad access to shared storage, so this build is intended
for sideload / power-user use. Google Play has additional policy restrictions
for apps declaring `MANAGE_EXTERNAL_STORAGE`; a Play Store release would need a
separate policy review and may need a different storage design.

## Build

For Linux Mint x64 build requirements and exact restore, build, and APK publish
commands, see [`../../TRANSFER_GUIDE.md`](../../TRANSFER_GUIDE.md).

Required tools are .NET SDK 10 with the `android` workload, Java 17, Android
SDK Platform 36, and Android SDK Build-Tools 36.0.0. The APK targets
`arm64-v8a`.

Rebuild requires free internal storage for a full temporary output package and
can take several minutes. It runs through an Android foreground service, so
the app can be backgrounded. Folder selections and the last operation status
are saved, but interrupted builds cannot resume. Protected content/passcode
support is not provided. Generated fake PKGs require GoldHEN or an equivalent
HEN; update packages require their matching base game.

## Backport builder scope and limitations

- Backport Studio supports base-game packages (`CATEGORY=gd`) only. It patches recognized PS4 ELF64 little-endian x86-64 executables and the constrained plaintext FSELF subset below.
- For plain ELF, it applies supported SCE process/module SDK edits and supported library-version updates. For eligible FSELF, it unwraps the plaintext payload, applies the same ELF patcher, rebuilds the fake-SELF container and verifies an unwrap/re-wrap round trip before continuing.
- Eligible FSELF must use the recognized fake-SELF header and paired digest/payload table, have zero/empty fake-SELF digest tables, unencrypted and uncompressed payloads, complete ELF program-header coverage, and a matching `PT_SCE_VERSION` tail where present. No Sony SELF decryption is performed.
- **Retail SELF and encrypted/compressed SELF remain blocked.** Unknown layouts, incomplete payload coverage, non-empty digest tables, section-header-based ELF layouts, and unsupported program-header ranges are rejected rather than guessed.
- The builder then creates a GP4-backed fake PKG, reopens it, validates internal hashes and checks `SYSTEM_VER` against the selected target. These are structural checks only; they do not prove runtime compatibility or successful boot.
- Update (`CATEGORY=gp`) build execution remains paused until a base-game output is proven to boot. Package comparison remains read-only; DLC/add-ons are not supported by this base-game builder.
- The audit disables Build when scanning is incomplete, any SELF candidate falls outside the supported plaintext FSELF subset, any candidate is unknown/unreadable, or the source is outside the supported base-game scope. The build repeats these checks and works in a separate staging copy so the selected source remains unchanged.
- The output is a **fake PKG for GoldHEN/HEN**, not a retail-signed package. Test only on a backed-up jailbroken PS4.

This remains a bounded experimental backport path, not a universal backporter. FSELF round-trip validation verifies the container transformation, not firmware compatibility. Runtime boot testing is still required.

## Update builder validation notes

The update path creates a first/cumulative fake Update PKG for GoldHEN/HEN and
validates its container hashes and base-game digest linkage. This is structural
validation only: no generated update in this source package has been proven to
boot or install correctly on a physical PS4. The current `CUSA56821` sample
remains unsupported because its base contains SELF files outside the supported plaintext fake-SELF subset and its update
contains at least one unrecognized executable candidate.


## Direct Package Installer

The Direct Installer uses the GoldHEN-compatible BinLoader path from
[marcussacana/DirectPackageInstaller](https://github.com/marcussacana/DirectPackageInstaller),
pinned to upstream commit `ca7bade66737fede3b0e7bad73b665e0a4d4ff39` and
verified against its Git blob SHA. It does not call the Remote Package Installer
API and does not use FTP.

On first use, the app downloads the upstream payload over HTTPS into its private
cache and verifies the Git blob SHA before executing/sending it. The payload is
not bundled in the APK. The upstream project is GPL-3.0; its license text is
included under `ThirdPartyLicenses/GPL-3.0.txt`, and its corresponding source
remains available in the upstream repository's `Payload/` directory.

The phone and PS4 must be on the same LAN, with GoldHEN BinLoader enabled.
The installer tries the upstream GoldHEN/Mira payload ports (9090, 9021, then
9020). The phone opens TCP port 9898 to serve the selected PKG and keeps the
screen awake while the installer session is active; keep Wi-Fi connected until
the PS4 finishes downloading. The implementation supports the local PKG file path,
HTTP byte-range requests, and package manifests split into chunks of up to 4 GiB.
It has not yet been validated against a physical PS4 in this source package.


## Backport 0.3.7 — Base Game validation focus

This increment focuses on Base Game (`CATEGORY=gd`) builds. Update (`CATEGORY=gp`) build execution is paused until Base Game runtime boot validation is complete; package comparison remains read-only.

Target firmware is mapped to an explicit PS4 SDK version. Firmware and SDK version strings are not interchangeable. For example, target firmware `8.00` maps to SDK `8.008.041` (`0x08008041`), not `8.000.001`. Targets without an explicit mapping are rejected rather than assigned a fabricated SDK value. The mapping follows the PS4 SDK version list and Flatz-style packed major/minor/patch encoding.

A successful Fake PKG build and hash check do not prove runtime compatibility. Test on a backed-up jailbroken PS4 and retain the original dump.


## Backport 0.3.8 — plaintext FSELF support

- Added a strict parser/unwrapper for fake-SELF containers whose payload entries are already plaintext and uncompressed.
- Added FSELF rebuilding after ELF metadata patching, preserving the original fake-SELF program identifiers and validating the rebuilt file by unwrapping it again and byte-comparing the ELF.
- Encrypted, compressed, retail SELF, unknown SELF layouts, and payloads with incomplete segment coverage remain blocked.
- The original selected dump/PKG is not modified; all processing happens in the existing staging workspace plus temporary files.
- This does not prove that a resulting fake PKG boots on hardware. Runtime compatibility, package metadata correctness, and firmware-specific behavior still require testing on a backed-up test console.
