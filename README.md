# Round Audio

A Windows mixer for your mic, headset and soundboard, built as a free replacement for Voicemeeter Potato's trial.

## Features

- **Microphone:** gain, noise gate, compression, warmth/clarity, pitch, and voice and "troll" presets (COM mic, Earrape, Radio, Walkie-talkie, Cave, Demon and more), plus distortion, bitcrush, echo and reverb.
- **AI voice changer:** real-time RVC voice conversion on NVIDIA GPUs (CUDA), with a voice picker, pitch and chunk-size controls. About 0.3 s of delay at the default settings.
- **Soundboard:** 6 pads with global hotkeys (Ctrl+Shift+F1–F6), clips up to 10 minutes. Each pad is a track with crop, speed, pitch, reverse, fades, filters, drive, bitcrush, echo and reverb.
- **Audio replay:** keeps recording the last 10 s to 10 min of desktop audio or a single app, like OBS's replay buffer. Ctrl+Shift+F12 clips it straight onto a pad.
- **Headset:** Windows volume control and a 10-band EQ that drives [Equalizer APO](https://sourceforge.net/projects/equalizerapo/) when it is installed on the headset.
- **Routing:** sends your mic and soundboard to Discord, OBS or games through [VB-CABLE](https://vb-audio.com/Cable/). Pick **CABLE Output** as the microphone there.

## Requirements

- Windows 10 2004 or later (per-app audio capture needs it), 64-bit
- [VB-CABLE](https://vb-audio.com/Cable/) to send audio to other apps
- Optional: [Equalizer APO](https://sourceforge.net/projects/equalizerapo/) installed on your headset with its Device Selector
- Optional, for the AI voice: an NVIDIA GPU with a recent driver (CUDA 13), and the model files described below

## Download

Get `RoundAudio.exe` from [Releases](../../releases). It's a single self-contained file, so no .NET install is needed.

## Build

```
dotnet publish RoundAudio.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o Release
```

Needs the .NET 10 SDK. Self-tests: `RoundAudio.exe --selftest` (exit code 0 = all pass).

## AI voice setup

The AI files are not in this repo. Round Audio looks for them in `%LOCALAPPDATA%\RoundAudio\ai`:

| File | Source |
|---|---|
| `contentvec.onnx` | Export [lengyue233/content-vec-best](https://huggingface.co/lengyue233/content-vec-best) (MIT) with `tools/rvc-export/export_contentvec.py` |
| `rmvpe.onnx` | [lj1995/VoiceConversionWebUI](https://huggingface.co/lj1995/VoiceConversionWebUI) (MIT) |
| `cuda\*.dll` | NVIDIA's CUDA 13 runtime, cuBLAS, cuFFT, cuDNN 9 and NVRTC DLLs (from the `nvidia-*` pip wheels) |
| `voices\*.onnx` | RVC voice models, converted with `tools/rvc-export/export_rvc.py` |

`export_rvc.py` runs against an [RVC](https://github.com/RVC-Project/Retrieval-based-Voice-Conversion-WebUI) checkout at tag `2.2.231006`, in a Python 3.10 venv with `torch`, `onnx` and `transformers`. It does two things on top of RVC's own exporter:
- It rewrites the relative attention so the model works at any length (RVC's exporter freezes it at 200 frames).
- It adds a `skip` input, so real-time use only decodes the audio it keeps.

It checks its output against the original model before exporting.

Only use voice models whose license allows voice-changer use, and never clone a real person's voice without their consent.

Test the AI pipeline: `RoundAudio.exe --ai-test <voice> in.wav out.wav <semitones> <chunkMs>`.

## Credits

[NAudio](https://github.com/naudio/NAudio) (MIT), [ONNX Runtime](https://github.com/microsoft/onnxruntime) (MIT), [RVC](https://github.com/RVC-Project/Retrieval-based-Voice-Conversion-WebUI) (MIT), [ContentVec](https://github.com/auspicious3000/contentvec) (MIT), RMVPE (MIT).
