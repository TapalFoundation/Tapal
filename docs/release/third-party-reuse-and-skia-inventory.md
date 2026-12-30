# Third-Party REUSE & SkiaSharp Binary Notice Inventory (21 Sections)

**Scope:** Resolves `L2324` & `L2251` source-level REUSE/notice classification for all `21` upstream component sections bundled in [SkiaSharp-THIRD-PARTY-NOTICES.txt](../../THIRD_PARTY_NOTICES/SkiaSharp-THIRD-PARTY-NOTICES.txt) (SkiaSharp `3.119.4`) alongside top-level shipped binary notices (`SQLCipher`, `BouncyCastle.Cryptography 2.6.2`, `Inter OFL-1.1`, `Innvt Framework MPL-2.0`, `Kanakkupilla MIT`).

> **External Audit Gate Remaining:** Final native binary symbol stripping/inclusion audit against signed retail packages and formal legal counsel sign-off remain required before general public Store distribution (`L2251` / Store gates).

## 1. SkiaSharp `3.119.4` — Complete 21-Section Attribution & License Election Table

| # | Upstream Component | Lines in `SkiaSharp-THIRD-PARTY-NOTICES.txt` | Upstream SPDX / Terms | Election & Binary Disposition in Tapal |
| --- | --- | --- | --- | --- |
| 1 | `ANGLE` | `L10–L52` | `BSD-3-Clause` | Redistributed inside Skia native notice set; notice preserved. |
| 2 | `HarfBuzz` | `L56–L98` | `MIT-modern-variant` ("Old MIT" + per-file notices incl. Apple/IBM/Google/Mozilla/Codethink) | HarfBuzz exceptions documented (`ICU`/legacy sub-notices kept verbatim). |
| 3 | `skia` | `L102–L137` | `BSD-3-Clause` | Core 2D graphics engine used by Avalonia Skia backend; Google BSD-3 notice preserved. |
| 4 | `etc1` | `L141–L307` | `Apache-2.0` | Skia texture codec source attribution retained. |
| 5 | `gif` | `L311–L353` | `MPL-1.1 OR GPL-2.0-or-later OR LGPL-2.1-or-later` | **Elect `MPL-1.1`** (compatible with Apache-2.0 binary aggregation; notice retained). |
| 6 | `libpng` | `L357–L491` | `libpng-2.0` (Libpng permissive license) | PNG raster codec attribution retained verbatim. |
| 7 | `DNG SDK` | `L495–L594` | `LicenseRef-Adobe-DNG-SDK` (Adobe Systems custom license) | Custom Adobe DNG SDK terms preserved; Tapal uses Skia raster decode only (non-DNG UI/avatar image codecs) and requires final binary symbol check before release. |
| 8 | `expat` | `L598–L625` | `MIT` | XML parser attribution retained. |
| 9 | `freetype` | `L629–L846` | `FTL OR GPL-2.0-or-later` | **Elect `FTL` (FreeType License)**; explicit FreeType credit added to [NOTICE](../../NOTICE). |
| 10 | `ICU` | `L850–L1241` | `ICU` + nested dictionary notices (Thai/Burmese/Lao/Khmer/CJ/CJK dictionaries) | All nested ICU dictionary copyright blocks preserved intact (`L850–L1241`). |
| 11 | `imgui` | `L1245–L1271` | `MIT` | Debug/upstream Skia notice retained if compiled in upstream SDK. |
| 12 | `jsoncpp` | `L1275–L1335` | `MIT` (dual MIT / Public Domain) | Elected `MIT`; author disclaimer preserved. |
| 13 | `libjpeg-turbo` | `L1339–L1432` | `IJG AND BSD-3-Clause AND Zlib` | Multi-license portion notices (Independent JPEG Group + Modified BSD + SIMD zlib) preserved verbatim. |
| 14 | `libwebp` | `L1436–L1470` | `BSD-3-Clause` (with Google WebM patent grant) | Permissive BSD-3 + WebP notice retained. |
| 15 | `libmicrohttpd` | `L1474–L1996` | `(LGPL-2.1-or-later OR eCos-2.0)` (no HTTPS) / `LGPL-2.1-or-later` (with HTTPS) | Included only in upstream SkiaSharp notice compilation for Skottie HTTP server dev builds. **Tapal runtime boundary:** Tapal does NOT enable or invoke Skia microhttpd server symbols; non-HTTPS / symbol absence audit must be confirmed on final retail native binaries to maintain Apache-2.0 compliance. |
| 16 | `piex` | `L2000–L2206` | `Apache-2.0` | Platform Independent EXIF preview extractor; Apache-2.0 retained. |
| 17 | `sdl` | `L2210–L2233` | `Zlib` | Permissive Zlib notice retained. |
| 18 | `sfntly` | `L2237–L2443` | `Apache-2.0` | Font subsetter/table library; Apache-2.0 retained. |
| 19 | `SPIR-V Headers` | `L2447–L2477` | `MIT` | Khronos Group MIT attribution retained. |
| 20 | `SPIR-V Tools` | `L2481–L2687` | `Apache-2.0` | Khronos Apache-2.0 attribution retained. |
| 21 | `zlib` | `L2691–L2723` | `Zlib` (nested `mozzconf.h` under `MPL-1.1 OR GPL-2.0-or-later OR LGPL-2.1-or-later`) | Base `zlib` under permissive `Zlib`; **elect `MPL-1.1`** for `mozzconf.h`. |

## 2. Shipped Direct Native & Managed Third-Party Notice Summary

- **Apache-2.0:** Core Tapal client source, `Microsoft.*` / `Avalonia` / `MailKit` (`MIT`) / `MimeKit` (`MIT`) / `CommunityToolkit.Mvvm` (`MIT`) / `Avalonia.Fonts.Inter` (`OFL-1.1`).
- **BSD-3-Clause:** SQLCipher (`THIRD_PARTY_NOTICES/SQLCipher.txt`).
- **MIT:** `BouncyCastle.Cryptography 2.6.2` (`THIRD_PARTY_NOTICES/BouncyCastle.Cryptography-LICENSE.md`), `SkiaSharp` managed bindings (`THIRD_PARTY_NOTICES/SkiaSharp-LICENSE.txt`), `Kanakkupilla-MIT.txt`.
- **MPL-2.0:** `Innvt Framework` presentation observers (`THIRD_PARTY_NOTICES/Innvt-MPL-2.0.txt`).
- **REUSE Metadata:** [REUSE.toml](../../REUSE.toml) declares explicit per-section SPDX classifications (`FTL`, `MPL-1.1`, `BSD-3-Clause`, `MIT`, `Apache-2.0`, `Zlib`, `ICU`, `libpng-2.0`, `IJG`, `LGPL-2.1-or-later`, `LicenseRef-Adobe-DNG-SDK`) instead of leaving an unclassified blanket override.
