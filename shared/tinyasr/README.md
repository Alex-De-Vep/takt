# TinyASR

Takt builds one static library per target architecture from a pinned revision of [TinyASR](https://github.com/dkaraush/tinyasr). The library exposes its original [C interface](include/tinyasr.h). The same source revision, API, model catalog and notices can be shared by multiple clients. Each client handles its own audio input, downloads and UI. Only macOS currently links this library.

## Build for Apple Silicon

Use Git, Python 3 and a current stable Rust compiler with the Apple Silicon standard library. The Xcode target runs this step automatically. The first build fetches only the library sources and headers. Set `RUSTC` to an absolute path if Rust is outside PATH and `~/.cargo/bin`.

```sh
MACOSX_DEPLOYMENT_TARGET=26.0 python3 shared/tinyasr/build.py \
  --target aarch64-apple-darwin --output apps/macos/.build/TinyASR/libtinyasr.a
```

The build reuses the archive when its inputs and target match. Delete the generated archive to force a fresh build after changing the local toolchain. The build never installs a service or downloads language packs.

## Models and notices

[TinyASRModels.json](TinyASRModels.json) lists the compressed files from [TelegramMessenger/TinyASR](https://huggingface.co/TelegramMessenger/TinyASR). Each file has an exact byte count and SHA-256 digest. Language codes come from the TZF headers and include script and regional variants. Several packs may support the same language. Silero VAD and TinyPar are shared across packs.

When updating the engine, review its license and build flags, update the pinned commit and copy the upstream C header unchanged. When updating the models, pin the Hugging Face revision, verify the language codes, sizes and digests, and test actual downloads and recognition. Keep [TinyASRNotices.txt](TinyASRNotices.txt) synchronized and ship it with each client.

The macOS adapter is in [Planner/Speech](../../apps/macos/Planner/Speech). Run the `LocalTranscriptionTests` suite in an isolated test host. The optional download and recognition test accepts a Base64-encoded synthetic Russian M4A containing the word “встреча” in `TINYASR_TEST_AUDIO`. The test uses a temporary model directory.
