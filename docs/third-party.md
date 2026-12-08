# Third-party components

The distribution is a self-contained Windows x64 development candidate. The application uses separate executables for archive and media operations. This file does not assign a license to the user's application source.

| Component included in the archive | Version | License and evidence |
|---|---|---|
| .NET runtime and WindowsDesktop/WPF | 10.0.10 | MIT; original runtime LICENSE, THIRD-PARTY-NOTICES and WindowsDesktop LICENSE from the actual NuGet runtime packs are in `third-party/licenses`. |
| Microsoft.Data.Sqlite.Core | 10.0.10 | MIT, copyright Microsoft. LICENSE from its package repository commit `f7d90799ce4ef09a0bb257852a57248d2a8fb8dd` is included. |
| System.Security.Cryptography.ProtectedData | 10.0.10 | MIT, copyright Microsoft; uses Windows DPAPI for the default archive password. The original package metadata and third-party notices are included with the .NET MIT license. |
| SQLitePCLRaw core, provider, batteries/config | 3.0.5 | Apache-2.0, copyright 2014–2025 SourceGear, LLC. Original LICENSE from commit `ed046114d5a30534e13294d94d78eb73de896ad4` is included. |
| SQLite native `e_sqlite3.dll` | Package 3.53.4 | Public domain; original package LICENSE is included. |
| 7-Zip `7z.exe` and `7z.dll` | 26.03 | Unmodified official binaries. LGPL2.1 or later, BSD portions and the unRAR restriction; original LICENSE and full LGPL2.1 text are included. Complete official corresponding source is `third-party/sources/7z2603-src.7z`. |

7-Zip source URL: [official 26.03 release](https://github.com/ip7z/7zip/releases/tag/26.03). The source archive SHA256 is `41E2A7C0E9F838351C625E01F0F581A2188BB3DDA10C8E0B4A852DA26546FFE2`; build instructions and unRAR notices are in its `DOC` directory. [7-Zip license information](https://www.7-zip.org/license.txt) includes the restriction against using unRAR sources to recreate the RAR compression algorithm.

FFmpeg and ffprobe binaries are not included in the GameLibrary distribution archive. First use can download the pinned 9.0.2 ZIP directly from its producer, preserving the producer's LICENSE, README and download provenance. The producer describes these static builds as GPLv3: [Gyan build information](https://www.gyan.dev/ffmpeg/builds/). [FFmpeg legal information](https://ffmpeg.org/legal.html) explains the distinction between its optional GPL components and LGPL builds. The downloaded binaries have additional dependencies; the GameLibrary archive does not claim that the FFmpeg source tag alone constitutes their complete corresponding source. To redistribute those binaries, independently satisfy their licensing/source obligations.

Original external games, archives and videos are user-provided inputs and are not part of this distribution. No installed VLC executable, user data, test library, credentials, old app or downloaded content is packaged.
