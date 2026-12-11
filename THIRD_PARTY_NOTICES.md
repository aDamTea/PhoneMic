# Third-party software

PhoneMic's own code is under the MIT licence (see `LICENSE`). The apps use, and the Windows build bundles, the following work by others. Each keeps its own licence; the full texts are in the projects named here.

## Bundled in this repository

| What | Where | Licence |
|---|---|---|
| Unitra Virtual Audio Cable driver (Microsoft-signed package, unchanged) | `PhoneMicWindows/drivers/cable/` | MIT; based on Virtual-Audio-Driver and AudioMirror (MIT) and Microsoft sample code (MS-PL). See `UnitraMic-NOTICE.txt` and https://github.com/unitra-ai/Unitra.Mic.Driver |
| WebRTC audio processing (AEC3), as `PhoneMicAec.dll` | `PhoneMicWindows/native/` | BSD-3-Clause (webrtc-audio-processing 2.1, freedesktop's copy of Google's WebRTC code) |
| Abseil, linked into `PhoneMicAec.dll` | `PhoneMicWindows/native/` | Apache-2.0 |
| Gradle wrapper | `PhoneMicAndroid/gradlew*`, `gradle/wrapper/` | Apache-2.0 |

## Added at build time

| What                                                                                                                                                      | Used by            | Licence                                                    |
| --------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------ | ---------------------------------------------------------- |
| adb (Android SDK Platform-Tools, unchanged; `build.bat` copies it from the Android SDK and the Windows app embeds it for USB mode, with its `NOTICE.txt`) | Windows app        | Apache-2.0 and others, see the NOTICE file                 |
| NAudio (`NAudio.Wasapi`)                                                                                                                                  | Windows app        | MIT                                                        |
| Concentus (.NET port of Opus)                                                                                                                             | Windows app        | BSD-3-Clause (as Opus)                                     |
| YellowDogMan.RRNoise.NET (RNNoise noise suppression)                                                                                                      | Windows app        | RNNoise: BSD-3-Clause; see the package for the wrapper     |
| QRCoder                                                                                                                                                   | Windows app        | MIT                                                        |
| Windows SDK projection (`Microsoft.Windows.SDK.NET.dll`, put into PhoneMic.exe by the .NET SDK for the Windows target)                                    | Windows app        | MIT (C#/WinRT)                                             |
| System.Security.Cryptography.ProtectedData                                                                                                                | Windows app        | MIT (.NET)                                                 |
| xUnit, Microsoft.NET.Test.Sdk                                                                                                                             | Windows tests      | Apache-2.0 / MIT                                           |
| AndroidX, Jetpack Compose, Material 3                                                                                                                     | Android app        | Apache-2.0                                                 |
| Concentus for Java (`io.github.jaredmdobson:concentus`)                                                                                                   | Android app        | BSD-3-Clause                                               |
| Google code scanner (`play-services-code-scanner`)                                                                                                        | Android app        | Google APIs / Android SDK terms                            |
| JUnit 4, org.json                                                                                                                                         | Android unit tests | EPL-1.0 / JSON licence (public domain since 2023 versions) |

If you distribute builds, check each project's current licence text: versions are pinned in
`PhoneMicWindows/PhoneMic.csproj`, `PhoneMicTests/PhoneMicTests.csproj` and
`PhoneMicAndroid/app/build.gradle.kts`.
