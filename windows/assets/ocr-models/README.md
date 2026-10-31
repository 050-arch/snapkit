# Built-in OCR models (snapkit O1)

snapkit's default text recognition runs these PaddleOCR models locally with ONNX Runtime. They are copied next to `snapkit.exe` as `ocr-models\`.

| File | Source file | Size |
|---|---|---|
| `det.onnx` | `onnx/PP-OCRv6/det/PP-OCRv6_det_small.onnx` | 9.9 MB |
| `rec.onnx` | `onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx` | 21.2 MB |
| `dict.txt` | `paddle/PP-OCRv6/rec/PP-OCRv6_rec_small/ppocrv6_dict.txt` | 75 KB |
| `model.txt` | written by snapkit: name and the post-processing thresholds from the model's `inference.yml` | |

- Source: ModelScope [RapidAI/RapidOCR](https://modelscope.cn/models/RapidAI/RapidOCR), the RapidOCR project's model store. These are ONNX conversions of the official PaddleOCR weights.
- License: Apache License 2.0 (PaddleOCR, https://github.com/PaddlePaddle/PaddleOCR, and RapidOCR, https://github.com/RapidAI/RapidOCR).
- Why v6 small: on snapkit's sample screens (`tests/Ta.OCR.Tests/Paddle/SampleScreens.cs`) it read every character of the document and dark-UI samples correctly. PP-OCRv5 mobile dropped spaces between Chinese and Latin text, read `0x` as `Ox` and `I'll` as `I"Il`.

To try another model set without rebuilding, point the environment variable `SNAPKIT_OCR_MODELS` at a folder with the same four files.
