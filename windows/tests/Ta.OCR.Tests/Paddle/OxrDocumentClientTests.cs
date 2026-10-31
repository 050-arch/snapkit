using System.Net;
using Ta.OCR.Engines.Oxr;
using Ta.OCR.Models;

namespace Ta.OCR.Tests.Paddle;

/// <summary>snapkit O1：OXR 文档模式的响应解析与排版（响应结构取自对免费接口的实测）。</summary>
public sealed class OxrDocumentClientTests
{
    private const string LinesResponse = """
        {"code":0,"message":"任务成功","data":{"result":{"outputs":{"json":{"pages":[{"page_num":0,"page_size":{"w":900,"h":330},"blocks":[
          {"idx":0,"type":"Text","bbox":[20.0,20.0,601.0,46.7],"content":"直接下载：https://github.com/example/demo/releases/v1.0.zip","format":"text"},
          {"idx":1,"type":"Text","bbox":[20.7,55.1,474.1,79.8],"content":"API KEY 和 Base URL 都要原样保留，不能改成小写。","format":"text"},
          {"idx":2,"type":"Text","bbox":[21.9,170.9,207.0,195.7],"content":"1. 解压到 D:\\snapkit","format":"text"},
          {"idx":3,"type":"Text","bbox":[20.2,260.3,140.3,284.8],"content":"左栏：发布页","format":"text"},
          {"idx":4,"type":"Text","bbox":[479.4,261.6,749.4,287.7],"content":"Right Column: SHOW MORE","format":"text"}
        ]}]}}}}}
        """;

    // 实测：深色界面截图被整块判成表格，又把其中几行作为正文重复给出，外加一张图片块。
    private const string TableResponse = """
        {"code":0,"message":"任务成功","data":{"result":{"outputs":{"json":{"pages":[{"page_num":0,"page_size":{"w":620,"h":230},"blocks":[
          {"idx":0,"type":"Table","bbox":[10,8,610,220],"content":"<table><tr><td>名称</td><td>状态</td></tr><tr><td>snapkit.exe</td><td>RUNNING</td></tr><tr><td colspan=\"2\">A &amp; B</td></tr></table>","format":"html"},
          {"idx":1,"type":"Picture","bbox":[10,8,100,50],"content":"![](https://example.invalid/x.png)","format":"image"},
          {"idx":2,"type":"Text","bbox":[14,40,300,60],"content":"snapkit.exe RUNNING","format":"text"}
        ]}]}}}}}
        """;

    [Fact]
    public void 解析块并按坐标排版_行与原图一致()
    {
        var blocks = OxrDocumentClient.ParseResponse(LinesResponse);
        var result = OxrDocumentClient.ToResult(blocks, 900, 330, Array.Empty<string>());
        var lines = result.Text.Split('\n');

        Assert.Equal(5, blocks.Count);
        Assert.Equal("直接下载：https://github.com/example/demo/releases/v1.0.zip", lines[0]);
        Assert.Equal("API KEY 和 Base URL 都要原样保留，不能改成小写。", lines[1]);
        Assert.Equal(string.Empty, lines[2]);
        Assert.Equal("1. 解压到 D:\\snapkit", lines[3]);
        Assert.Matches("^左栏：发布页 {4,}Right Column: SHOW MORE$", lines[^1]);
        Assert.Equal(OCREnginePreference.Oxr, result.Engine);
        Assert.Equal("OXR 文档模式", result.EngineLabel);
    }

    [Fact]
    public void 表格转成每行一行_单元格用Tab分隔_表格里重复的正文和图片丢掉()
    {
        var blocks = OxrDocumentClient.ParseResponse(TableResponse);
        var result = OxrDocumentClient.ToResult(blocks, 620, 230, Array.Empty<string>());

        Assert.Equal("名称\t状态\nsnapkit.exe\tRUNNING\nA & B", result.Text);
        Assert.Equal(CaptureContentType.Table, result.ContentType);
    }

    [Fact]
    public void 服务端报错时说明原因() =>
        Assert.Contains("文件太大",
            Assert.Throws<InvalidOperationException>(() =>
                OxrDocumentClient.ParseResponse("{\"code\":1001,\"message\":\"文件太大\"}")).Message);

    [Fact]
    public async Task 按服务地址发multipart请求_带上Key和图片()
    {
        var handler = new CapturingHandler(LinesResponse);
        var client = new OxrDocumentClient(new HttpClient(handler));

        var blocks = await client.ParseAsync("http://127.0.0.1:8000/api/v1/", "sk-test", new byte[] { 1, 2, 3 }, CancellationToken.None);

        Assert.Equal(5, blocks.Count);
        Assert.Equal("http://127.0.0.1:8000/api/v1/parse/sync", handler.Uri!.ToString());
        Assert.Contains("name=api_key", handler.Body);
        Assert.Contains("sk-test", handler.Body);
        Assert.Contains("name=file", handler.Body);
        Assert.Contains("name=output_formats", handler.Body);
    }

    [Fact]
    public async Task 没填服务地址时直接提示去设置()
    {
        var client = new OxrDocumentClient(new HttpClient(new CapturingHandler("{}")));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ParseAsync(" ", string.Empty, new byte[] { 1 }, CancellationToken.None));
        Assert.Contains("OXR 服务地址", error.Message);
    }

    private sealed class CapturingHandler(string response) : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }

        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
        }
    }
}
