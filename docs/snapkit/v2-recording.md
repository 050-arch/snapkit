# V2: Screen recording

## How it works for the user

- Press Alt+A, select a region, click the red-dot button (录屏) on the toolbar.
- A red 2 px border marks the recorded region. A small dark bar under it shows a blinking dot, the elapsed time, and 暂停/继续, 完成, 取消.
- To stop: click 完成, or press Alt+A again (the capture hotkey finishes a running recording instead of starting a new capture).
- The MP4 goes to `Videos\snapkit\snapkit 录屏 yyyyMMdd-HHmmss.mp4` and is copied to the clipboard as a file, so Ctrl+V pastes it into a chat or a folder. The result bar shows size, length, whether sound was recorded, and the file name.
- The computer's sound (whatever is playing on the default output device) is recorded too.
- The microphone (default recording device) is off by default. Turn it on in Settings → 常规 → 录屏时录麦克风. With both on, the two are mixed into one track. With speakers rather than headphones, the microphone also picks up the computer's sound, so headphones avoid an echo.
- Settings → 常规 also has 录屏时录电脑声音 (on by default). The result bar says what was recorded: 含电脑声音和麦克风 / 含电脑声音 / 含麦克风 / 无声音, plus the reason when a source that was switched on could not be opened, for example "含电脑声音（麦克风：没有找到麦克风）".
- 取消 deletes the file. Pausing does not add the paused time to the video.
- The border and the bar are excluded from capture (`WDA_EXCLUDEFROMCAPTURE`) and never appear in the video, even when the bar sits inside a full-screen region.

## Engine (`src/Ta.Recording`)

- `ScreenRegionGrabber`: GDI `BitBlt` of the region into a DIB that lives for the whole recording, on a per-monitor-v2 thread so coordinates are physical pixels. The mouse pointer is drawn in with `DrawIconEx`.
- `RecordingRegion`: converts the selection to physical pixels with the same proportional method as the frozen-frame cropper (correct on mixed-DPI setups), then rounds width and height down to even numbers (H.264 4:2:0).
- `Mp4FrameWriter`: Windows' own H.264 encoder via WinRT `MediaStreamSource` + `MediaTranscoder`, no ffmpeg (no size or GPL cost). Hardware encoding first, software fallback.
  - Media Foundation reads uncompressed RGB bottom-up, so rows are copied in reverse.
  - The encoder rejects frames narrower than about 150 px or shorter than about 60 px. Smaller regions are centred on a black 160×96 canvas.
  - Bitrate is about 0.1 bit per pixel per frame, clamped to 1–16 Mbps.
  - A queue of 12 frames sits between capture and encoder. If the encoder falls behind, frames are dropped rather than memory growing.
- `ScreenRecorder`: 30 fps capture loop with `timeBeginPeriod(1)`. Timestamps come from `RecordingClock`, which counts only running time. When capture is slower than the frame rate, frames are spaced by real time, so the video length still matches the wall clock.
- `SystemAudioCapture` (V2b): WASAPI loopback on the default render device, polled every 10 ms. No microphone permission and no "Stereo Mix" device needed.
  - Output is 16-bit stereo PCM, which is what the AAC encoder accepts. Float, 16, 24 and 32-bit sources are converted.
  - Mono is duplicated to both channels. More than two channels: the first two are kept.
  - 88.2/96/176.4/192 kHz devices are decimated to 44.1/48 kHz.
- `AudioCapture.TryCreateMicrophone` (V2c): default capture device in shared mode, asking Windows' audio engine for 16-bit stereo at the system sound's sample rate (`AUTOCONVERTPCM`). That way a 16 kHz headset or a mono microphone needs no conversion code, and both sources line up sample for sample. If Windows' privacy settings block desktop apps from the microphone, the note says so and points to 设置 → 隐私和安全性 → 麦克风.
- `AudioMixer` (V2c): each source goes through its own `AudioTrackBuilder`, so each is a continuous track from frame 0 on the recording clock. The mixer adds them sample by sample, clips at the 16-bit limits (no automatic volume reduction), outputs only what every source has delivered, and pads the shorter one with silence at the end. One source passes straight through.
- If one source's device disappears mid-recording, that source becomes silence and the rest keeps recording.
- `AudioTrackBuilder` (V2b): keeps sound on the same clock as the video.
  - Loopback sends nothing while nothing is playing. Once the track falls more than 60 ms behind the recording clock, silence is filled in up to the clock, so later sound lands at the right moment and sync does not drift.
  - Sound that arrives while paused is dropped.
  - Sound goes to the encoder in 40 ms chunks.
- `Mp4FrameWriter` carries a second, AAC 128 kbps stream when audio is on. Audio chunks are never dropped.
- If there is no playback device or the audio encoder fails, the video is recorded without sound and the result bar says why ("无声音（…）").
- `RecordingSession`: recorder + bar + border, ends on 完成 / 取消 / `RequestFinish()`.
- Starting the encoder takes about 0.7 s. The bar appears only once recording has really started.

## Fixed along the way

- `PixelCanvas.CommitLayered` divided the 0–1 corner coverage by 255 again, so every HUD panel had alpha ≈ 1 and was invisible. This also hid the long-screenshot HUD inherited from upstream. Covered by `PixelCanvasAlphaTests`.

## Verified

- Encoder round trip: frames written, decoded back with the system decoder. Duration, orientation and colour channels are checked.
- Real recording with a pause: video length excludes the pause.
- Real windows: bar and border have capture exclusion, are placed as designed, 完成 saves, 取消 deletes, `RequestFinish` saves.
- A test pattern window recorded and a frame pulled back out of the MP4 matched pixel for pixel: 31 frames in 1.04 s, none dropped.
- Audio: an encoder round trip with a 440 Hz tone gives one AAC track of the right length. A real recording on this machine has `HasAudio = true`, and its track matches the picture length (1.045 s vs 1.043 s). `AudioTrackBuilder` tests cover silence fill, jitter tolerance, sync after silence, pause and final flush.
- Microphone (V2c): `AudioMixer` tests cover sample addition, waiting for the slower source, padding at the end, clipping and pass-through. On this machine real recordings with microphone only and with microphone plus system sound both give `HasMicrophone = true` and exactly one audio track of the right length. A probe read the microphone at 48 kHz in real time with a non-zero (quiet room) signal, so it is not being silenced by privacy settings.
- Not yet checked by hand:
  - listening to a recording with speech on the microphone;
  - the two switches in the Settings window (covered only by the build, not opened);
  - the whole Alt+A → toolbar → record path in the running app;
  - the mouse pointer in the video (the test did not move the real mouse);
  - audible sound in a recording (the tests played no sound, so the recorded track was silence).

## Not in this version

- Choosing a specific microphone or playback device (the Windows defaults are used), and a volume balance between the two.
- GIF export, region resizing while recording, and a countdown.
