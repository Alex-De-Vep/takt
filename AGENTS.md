# Working on Takt

Use English commit messages. Keep each platform's source, tests, resources, and build tooling together.

- **macOS** — Open `apps/macos/Planner.xcodeproj` and select **Planner → My Mac**. Follow the [macOS build guide](apps/macos/README.md) for `build-for-testing`, the showcase build, and the DMG. Update `apps/macos/scripts/generate_project.py` along with Xcode build settings. Preserve the app identifier and existing SwiftData migrations when changing build paths. Use an isolated library and a fake calendar for tests that launch the app.
- **Android** — Open `apps/android/` in Android Studio. From that directory run `./gradlew :app:assembleDebug :app:testDebugUnitTest :app:lintDebug` (use `.\gradlew.bat` in PowerShell). See the [Android guide](apps/android/README.md) for SDK requirements and installation.
- **Windows** — See the [Windows project status](apps/windows/README.md).
- **Sync API** — See the public [protocol guide](docs/sync-api/API.md) and [OpenAPI snapshot](docs/sync-api/openapi.json). Server source and deployment tooling are maintained in the private [takt-server repository](https://github.com/Alex-De-Vep/takt-server). Preserve compatibility with released clients when changing the contract.

Report which checks actually ran. Compiling the macOS test sources with `build-for-testing` does not execute them.
