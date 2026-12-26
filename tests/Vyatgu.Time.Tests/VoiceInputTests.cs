using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class VoiceInputTests
{
    private sealed class Media : HttpMessageHandler, IHttpClientFactory
    {
        public int Downloads;
        public byte[]? Audio;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Null(request.Headers.Authorization);
            if (request.Method == HttpMethod.Post)
            {
                Audio = await request.Content!.ReadAsByteArrayAsync(ct);
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"text":"покажи пары завтра"}""") };
            }
            if (++Downloads == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://media.example.test/file.ogg");
                return redirect;
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        }
    }

    [Fact]
    public async Task MaxMediaRedirectGoesToSameDecoderAsWeb()
    {
        using var media = new Media();
        var voice = new VoiceInput(media, "http://voice:8090/recognize", NullLogger<VoiceInput>.Instance);
        var output = await voice.RecognizeAsync("https://media.max.ru/sample", default);
        Assert.Equal("покажи пары завтра", output.Text);
        Assert.Equal(2, media.Downloads);
        Assert.Equal(new byte[] { 1, 2, 3 }, media.Audio);
    }

    [Theory]
    [InlineData("http://media.example.test/file")]
    [InlineData("https://127.0.0.1/file")]
    [InlineData("https://[::1]/file")]
    [InlineData("https://media.example.test:8080/file")]
    public async Task UnsafeMediaUrlsAreRejectedBeforeDownload(string url)
    {
        using var media = new Media();
        var voice = new VoiceInput(media, "http://voice:8090/recognize", NullLogger<VoiceInput>.Instance);
        Assert.Null((await voice.RecognizeAsync(url, default)).Text);
        Assert.Equal(0, media.Downloads);
    }
}
