PkgManager 0.3.11 - encrypted SELF diagnostic overlay

Apply this overlay at the root of the existing PkgManager-Update repository.
It changes SelfFileProcessor.Analyze only.

Purpose:
- Recognize the observed PS4 SELF keyType 0x501 variant for diagnostics.
- Count encrypted/compressed-marked entries and validate basic entry ranges.
- Detect an embedded ELF64 header for reporting.
- Keep CanUnwrapPlainElf=false and block unwrap/patch/repack.
- It does NOT decrypt, authenticate, resign, or modify right.sprx.

After applying, rebuild the Android project and run Audit again.
Expected right.sprx diagnosis: keyType 0x501 and encrypted-marked entries,
with explicit message that payload decryption is unsupported.

This source was not compiled in this environment. Compile and test on the user's
Linux/.NET Android setup before using it on any game package.
