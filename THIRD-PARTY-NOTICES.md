# Third-party notices · 第三方许可

FuFuCode itself is licensed under the [MIT License](LICENSE). The 2.x native packages share the .NET runtime between App, CLI, FUI and FumoHost. They do not bundle Node.js or external agent runtimes. Bundled dependency notices are generated per release under `licenses/` in each package.

The [FUMO runtime license texts](assets/licenses/FUMO-RUNTIMES.txt) cover Jint (BSD-2-Clause), Acornima (BSD-3-Clause), Lua-CSharp (MIT) and Roslyn (MIT). The [Fluent System Icons license](assets/licenses/FLUENT-SYSTEM-ICONS-LICENSE.txt) applies to the icon assets. Optional extensions and separately installed runtimes retain their own licenses.

[FuFuReFS](https://github.com/iron-water/FuFuReFS) is used for filesystem cloning under the [MIT License](vendor/FuFuReFS/LICENSE). The native hosts ship its license as `licenses/FuFuReFS-LICENSE.txt`.

> Note: Clean clones and release builds do not ship `reference/UniGetUI`, `tmp/`, `tests/`, or local `*.local` development artifacts.
