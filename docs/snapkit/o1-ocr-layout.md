# O1: text extraction and translation that match the screenshot

## The problem

Extract text (取字) and translate (翻译) came back unusable (user test, 2026-10-31):

- Lines were run together into one block. Two causes:
  - The result window is a Win32 EDIT control, which only breaks lines on `\r\n`. snapkit passed `\n`, so every line showed as one paragraph ("releasesI'll").
  - The clipboard got bare `\n` too, and some apps paste that as one line.
- Windows' built-in OCR read Chinese badly:
  - It put a space between every Chinese character ("直 接 下 载").
  - It misread characters (`https` → `hgps`).
  - It merged left and right columns into one line.
- Translation sent the whole run-together text to the model in one piece. The model rewrote it as a paragraph, losing the line structure.

## What changed

1. **Default engine: PaddleOCR PP-OCRv6 small, run locally with ONNX Runtime on the CPU** (`src/Ta.OCR/Engines/Paddle`).
   - Detection: DB model → probability map → connected regions → boxes expanded by `area × unclip_ratio / perimeter`. Thresholds come from the model's own `inference.yml`.
   - Recognition: each box cropped with 10% extra height (so underscores and descenders are not cut), scaled to 48 px high, batched by width, CTC-decoded.
   - Vertical boxes are rotated first.
   - Two small corrections, both from measured failures:
     - Wide gaps inside one box (columns separated by several spaces) are restored from the character positions in the CTC output. A normal single space is never touched.
     - `Ox` followed by hex digits becomes `0x`.
   - Falls back to Windows OCR only if the model files are missing or the engine fails (`BuiltInOcrEngine`).
   - Models: `windows/assets/ocr-models` (31 MB), copied next to the exe. The README there says where they come from and why v6 rather than v5.
2. **Layout from positions** (`src/Ta.OCR/Text/ScreenTextLayout.cs`). It only arranges text and never changes a character.
   - Lines are boxes that overlap vertically by half or more, read left to right.
   - Separate boxes on one line (columns, table cells) get spaces in proportion to the gap.
   - A line starts with spaces in proportion to its distance from the leftmost text.
   - A blank line goes in where the gap between lines is clearly larger than the normal line gap: the lower quartile of the gaps, plus 0.45 of the line height.
3. **Translation line by line.**
   - Every recognized line or cell is translated on its own, in one request.
   - The prompt forbids merging or splitting items, and keeps URLs, paths, code, numbers, names and ALL-CAPS acronyms with their case.
   - Lines that only lose by translation are kept as they are and not sent: URLs, emails, paths, file names, version numbers, identifiers, digits and symbols.
   - If the model returns an incomplete answer, the request is retried in batches of 12. A line that still fails keeps its original text.
   - The translation is rendered with the same layout as the source, so it has the same lines, blank lines and columns. This holds for both the in-place image mode and the text mode. The result window shows the translation first, then the source.
4. **Line breaks reach the screen and other apps.** The result window and the clipboard use `\r\n`. The window no longer wraps long lines (it scrolls sideways), so each line on screen is one line of the screenshot.
5. **Optional OXR document mode** (Settings → 识别 → OCR 引擎 → OXR 文档模式).
   - Sends the selection to a configured OXR server's `/parse/sync`. Tables come back as rows with tab-separated cells.
   - Text blocks that OXR repeats inside a table are dropped.
   - SoMark's free public endpoint is filled in only after a warning dialog: the screenshot is uploaded, there is no privacy statement, and requests queue.
   - OXR merges wrapped lines into paragraphs, so it is meant for documents and tables, not for 1:1 screenshots.

## O2: formats, a resizable result window, and a readable in-place translation

User feedback after O1: the layout is right. They wanted a choice of copy format and a resizable result window, and they asked what the "mosaic" image shown during translation was.

1. **Copy formats** (buttons at the bottom left of the result window: 纯文本 / Markdown / 表格).
   - 纯文本 (default) is O1's 1:1 layout.
   - Markdown (`ScreenTextLayout.RenderMarkdown`) adds structure:
     - A single line at least 1.35× the body line height becomes a heading (#, ## or ### by size).
     - A line starting with • · ● ▪ – - * becomes `- `, and `1.` `1、` `1)` becomes `1. `.
     - Two or more consecutive rows with the same number of left-aligned columns become a table.
     - A `#` or `>` at the start of a plain line is escaped.
     - Bold and colour cannot be detected from OCR.
   - 表格 (`RenderTabbed`) joins the cells of a row with a tab, for Excel.
   - Clicking a format shows it, copies it (for translations only the translation part), and remembers it in `resultTextFormat`. The next extraction or translation is copied in that format straight away.
   - Results without layout (AI recognition, whole-text translation, errors) show no format buttons.
2. **Resizable result window.** The window covered its own frame, so edges could not be dragged. All four edges and corners now resize it, with a minimum of 560 × 300. Position and size are saved in `resultWindowBounds` and reused when they are still on a monitor.
3. **The "mosaic" was the in-place translation image, and it was broken in three ways inherited from upstream:**
   - `TextOutW` draws from the top of the character cell by default, but the code passed the baseline, so each glyph was pushed down by its ascent and mostly fell outside the mask. Only slivers were drawn, and this also broke the bilingual image.
   - The cover box used the average colour of the region, text included, so it came out grey. It was also only 96% opaque, so the original showed through. Now it uses the median of the ring just outside the box, fully opaque.
   - The font shrank to 7 px whenever the translation was wider than the source line. Now it uses the free space to the right first (up to the next segment on the row or the image edge), stops at 0.62 of the source height, and only then wraps, growing the cover with it.
   - It was pinned through the generic pin, which shrinks anything above 640 × 480, so it could not cover the source. `IPinController.PinOver` pins at the selection's exact pixel size.
4. **Translation defaults to text only** (`translationDefaultMode` unset → `textOnly`), so only the result window appears. In-place and bilingual images stay in Settings → 翻译 with clearer names. The shell now also accepts `bilingualImage`, which the settings page writes, so the bilingual option works.

Not verified on screen: the format buttons and edge resizing (window code builds, logic is covered by tests, nobody has dragged it yet), and the in-place pin's position on a scaled display (this PC is at 100%).

## Measured

Sample screens drawn with known text (`tests/Ta.OCR.Tests/Paddle/SampleScreens.cs`):

| Sample | PP-OCRv6 + layout |
|---|---|
| White document: URL, `API KEY`, wrapped line, blank lines, numbered list, two columns | identical to the source |
| Dark UI, 9 pt: three columns, `RUNNING`, `0xC00D3E85`, `MF_E_INVALIDMEDIATYPE` | identical to the source |
| Columns separated by 4 spaces in one string, dark 9 pt | identical, columns keep 2+ spaces |
| Chat text, Chinese and English mixed | every line, blank line and character right, except a few very narrow spaces between Chinese and English, and `•` read as `·` |

- PP-OCRv5 mobile on the same samples dropped Chinese–Latin spaces, read `0x` as `Ox` and `I'll` as `I"Il`, so v6 was chosen.
- Speed on this PC: 0.2–0.5 s per selection, including about 0.1 s of detection. The first recognition after start also loads the models, and the app preloads them in the background.
- The packaged `snapkit.exe --ocr-probe=<png>` ran the published build end to end. It reported `PP-OCRv6 本地识别`, with models and `onnxruntime.dll` in the ZIP.
- The ZIP grew from 83.8 MB to 113.8 MB (models 31 MB, ONNX Runtime 11.6 MB).

## Not verified

- A real translation request against a real model. The tests use a fake translation service, and the prompt is checked word for word.
- The two new settings panels on screen (OXR section, engine names), which were not opened.
- Very small text (below about 9 pt), rotated text, and handwriting.
