# Third-party notices

Bundled in `src/Ui/wwwroot`, with their licence texts next to the files. `shell.js` and `theme.css` in the same folder are this project's own files.

| What | Files | Version | Licence |
|---|---|---|---|
| Roboto (latin 300/400/500, math 400 for ∞) | `fonts/roboto-*.woff2`, `fonts/roboto-LICENSE.txt` | `@fontsource/roboto` 5.3.0 | SIL Open Font License 1.1 |
| Open Sans (latin, 400/700) | `fonts/open-sans-*.woff2`, `fonts/open-sans-LICENSE.txt` | `@fontsource/open-sans` 5.3.0 | SIL Open Font License 1.1 |
| Font Awesome Free icons (a subset as SVG symbols) | `icons.svg`, `icons-LICENSE.txt` | 6.7.2 | Creative Commons Attribution 4.0 (icons) |
| Flags (language list, server list) | `flags/*.svg`, `flags/LICENSE.txt` | `flag-icons` 7.6.0 | MIT (`flags/latam.svg`, the Latin America flag, is drawn for this project) |

Bundled in the backup tool's exe (`tools/backup`):

| What | Version | Licence |
|---|---|---|
| [WPF-UI](https://github.com/lepoco/wpfui) (NuGet `WPF-UI`) | 4.3.0 | MIT, copyright 2021-2025 Leszek Pomianowski and WPF UI Contributors |

Bundled in the launcher (`src/Launcher`):

| What | Version | Licence |
|---|---|---|
| [Velopack](https://github.com/velopack/velopack) (NuGet `Velopack`; the Setup and Update programs inside the release packages are Velopack's too) | 1.2.161 | MIT, copyright 2021 Caelan Sayler, 2024 Velopack Ltd. |
| [DXVK](https://github.com/doitsujin/dxvk) (the 32-bit `d3d9.dll` of the official release, `dxvk-3.2.1.tar.gz`, downloaded and checked by SHA-256 when the launcher is published, not kept in this repository; `src/Launcher/dxvk/LICENSE.txt`, shipped next to it) | 3.2.1 | zlib/libpng, copyright 2017 Philip Rebohle, 2019 Joshua Ashton, 2019 Robin Kertels, 2023 Jeffrey Ellison |

Bundled in the website and the launcher (`src/Ui`, the Donate page's QR codes):

| What | Version | Licence |
|---|---|---|
| [QRCoder](https://github.com/codebude/QRCoder) (NuGet `QRCoder`; only its encoder is used) with its `System.Drawing.Common` and `Microsoft.Win32.SystemEvents` dependencies (not used) | 1.9.0, 6.0.0, 6.0.0 | MIT, copyright 2013-2025 Raffael Herrmann and 2024-2025 Shane Krueger (QRCoder); Microsoft (the others) |

Bundled with the server (`server/Server`; NuGet packages, direct and transitive; checked against the package metadata, and all are permissive licences that the GNU AGPL-3.0 can include):

| What | Version | Licence |
|---|---|---|
| `Microsoft.AspNetCore.OpenApi`, `Microsoft.Data.Sqlite` (with `.Core`), `Microsoft.OpenApi` | 10.0.12, 10.0.12, 2.12.0 | MIT |
| `Swashbuckle.AspNetCore.SwaggerUI` (embeds the Swagger UI files that the server's admin pages serve) | 10.3.0 | MIT; Swagger UI: Apache-2.0 |
| `SQLitePCLRaw.bundle_e_sqlite3` (with `.core`, `.provider.e_sqlite3`, `.lib.e_sqlite3`; the native SQLite library) | 2.1.12 | Apache-2.0, copyright 2014-2024 SourceGear, LLC; SQLite itself is in the public domain |
| `SkiaSharp` and `SkiaSharp.NativeAssets.Linux.NoDependencies` (the harvest card drawn on a shared picture) | 3.119.1 | MIT, copyright Microsoft Corporation and Xamarin, Inc.; Skia itself: BSD 3-clause, copyright Google Inc. |
| [Sentry](https://github.com/getsentry/sentry-dotnet) (`Sentry.AspNetCore`, with `Sentry.Extensions.Logging` and `Sentry`; error tracking, started only with `sentry_dsn`) | 7.1.0 | MIT, copyright 2018 Sentry; the permission notice is below, and both images ship this file |

The SkiaSharp native library (`libSkiaSharp.so`) contains HarfBuzz, FreeType, libjpeg-turbo, libpng, libwebp, expat and zlib, each under its own permissive licence (the SkiaSharp.NativeAssets package's `THIRD-PARTY-NOTICES.txt`, with Skia's BSD terms, has their texts, and its `LICENSE.txt`: both are published with the server in `licences/`, `SkiaSharp-THIRD-PARTY-NOTICES.txt` and `SkiaSharp-LICENSE.txt`, and the image build fails without them). This software is based in part on the work of the FreeType Team (FreeType licence) and in part on the work of the Independent JPEG Group (libjpeg-turbo's IJG licence).

The server also embeds Roboto's variable fonts, upright and italic, in the cyrillic-ext, cyrillic, latin-ext and latin subsets (`server/Server/fonts/roboto-<subset>[-italic].woff2`; Roboto v3, the files Google Fonts served as `fonts.gstatic.com/s/roboto/v51/`), and serves them, with their licence text (`roboto-LICENSE.txt`, the same text as the website's), to the game's in-game pages instead of those pages loading them from Google: SIL Open Font License 1.1, copyright 2011 The Roboto Project Authors. The upright subsets are embedded a second time as TrueType (`server/Server/fonts/roboto-<subset>.ttf`: the same fonts, unpacked from the woff2 files, because SkiaSharp does not read woff2), under the same licence, for the harvest card the server draws on a shared picture.

It embeds Leaflet 0.7.1's style sheet and its two pictures (`server/Server/leaflet/leaflet.css`, `images/layers.png`, `images/layers-2x.png`, byte for byte the files cdnjs served for that version) and serves them, with the licence text (`LICENSE.txt`), to the lodge editor's frame page instead of that page loading them from a public CDN: BSD 2-clause, copyright 2010-2013 Vladimir Agafonkin, 2010-2011 CloudMade.

Bundled with the website (`src/Web`; NuGet packages besides those of `src/Ui`, direct and transitive):

| What | Version | Licence |
|---|---|---|
| [Sentry](https://github.com/getsentry/sentry-dotnet) (`Sentry.AspNetCore`, with `Sentry.Extensions.Logging` and `Sentry`; error tracking, started only with `SENTRY_DSN`) | 7.1.0 | MIT, copyright 2018 Sentry; the permission notice is below, and both images ship this file |

The punch-through server's image (`server/natpt`) is built from RakNet (commit `44ec8ec` of the public repository, one line of its message numbers changed at build time), copyright Oculus VR, LLC and its contributors, under the BSD 2-clause licence; RakNet's source is cloned during the build and is not in this repository.

The multiplayer list's distance dots use an offline IP database the operator supplies (the server's `geoip_file`; [DB-IP](https://db-ip.com) "IP to City Lite", [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)). It is not in this repository, not bundled and not downloaded by the server; the Servers page credits it with the link its licence asks for, and the server reads the MMDB format with its own small reader, so no package is added.

The server's tests also use `xunit.v3` (Apache-2.0) and `Microsoft.NET.Test.Sdk` (MIT); they are not shipped.

Font Awesome Free 6.7.2 by [@fontawesome](https://fontawesome.com), copyright 2024 Fonticons, Inc.; the icons are licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/); they were cut out of the SVG files unchanged except for being merged into one sprite, except `paw-regular`, which is the solid paw redrawn as an outline.

The licence of Sentry's .NET SDK (`Sentry.AspNetCore`, `Sentry.Extensions.Logging`, `Sentry`; server and website), version 7.1.0:

```
MIT License

Copyright (c) 2018 Sentry

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
