# M7: V1 finishing work

These are the items left open after M6.

## Real model connection test (M7a)

- 测试并保存, 测试连接 and the translation page's 测试 now send real requests (`Ta.Settings/Services/ProviderConnectionTests.cs`). Upstream used a fake that reported success even with a wrong key.
- They use the same Ta.AI clients as the main app and pick the protocol by provider: OpenAI-compatible, Azure, Claude or Gemini.
  - Text check: `Reply with exactly: OK`.
  - Vision check: a rendered "SNAPKIT 2026" JPEG plus the upstream connection-test prompt.
- Errors show the provider's own message. Timeouts and unreachable hosts get a plain-language hint.

## Native Claude / Gemini / Azure image recognition (M7a)

- Image recognition in the shell (`ProviderMultimodalService`) always sent the OpenAI chat format, whatever provider the profile used. It now goes through `MultimodalProviderClient`, which builds each provider's native request.
- With the general template, when the model answers only "no text in the image", recognition retries once with the recovery prompt, as the Mac version does.

## Long screenshot stitching fix (M4b-1)

- After appending a frame, `ScrollingImageStitcher` never updated its match base. Every later frame was matched against the first frame and its shift was added again. Frames at 0/40/80 px produced a 280 px image instead of 240 px, with content repeated. This hit every long screenshot of three or more frames.
- New tests check that a fixed top bar appears exactly once, and that a four-frame scroll gives the right height, 40 px seams, and the last frame's bottom row at the end.

## Annotate a pin (M4b-2)

- A new pin menu item, 标注… (key `e`), opens the annotation editor on the pin's current (cropped) image.
- Finishing in the editor replaces the pin in place: same origin, same display scale, crops in the editor respected. Copy and Save run as usual. Esc leaves the pin unchanged.
- The pre-annotation version goes to "restore last closed".
- The editor runs on its own STA thread, so other pins keep working.
- A real-window test drives the menu command over WM_COMMAND.
