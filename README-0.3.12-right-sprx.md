# PkgManager 0.3.12 — exact `right.sprx` preservation

## What changed

- Fixes the `attributes` byte check for the supplied `sce_sys/about/right.sprx`: the observed value is `0x12`, not `0x01`.
- Recognition is intentionally narrow: exact relative path, exact header tuple, exact size (15,860 bytes), and exact SHA-256 of the user-supplied sample.
- The matching file is retained byte-for-byte in the isolated build workspace. It is never decrypted, unwrapped, SDK-patched, or rewritten.
- Audit now reports it under `Known encrypted system SELF files retained unchanged`; it no longer counts it as a plaintext-FSELF blocker.
- The rule applies to both folder and PKG audit/build paths. Any different `right.sprx` or other encrypted SELF remains blocked.

## Critical limitation

This only removes the single-file parser/build gate for this exact sample. It does NOT decrypt or patch the module. Its runtime compatibility with the selected firmware is unknown. The reported `SYSTEM_VER` minimum of 9.00 is also separate from the target firmware (the latest screenshot selected 8.00); lowering package metadata does not prove that all code paths work on 8.00.

## Apply overlay

Extract the overlay at the root of `~/PkgManager-Update`, so the files land directly under `src/PkgManager.Android/`. Do not extract into a nested `PkgManager-0.3.9-work/` folder.

## Build

```bash
export DOTNET_ROOT="$HOME/dotnet-clean"
export PATH="$DOTNET_ROOT:$PATH"
dotnet publish src/PkgManager.Android/PkgManager.Android.csproj \
  -f net10.0-android -c Release -r android-arm64
```

This source was not compiled in the artifact-generation environment. A successful local Android publish and an audit showing one exact file retained unchanged are required before testing a built PKG.
