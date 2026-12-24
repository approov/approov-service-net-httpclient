using System.Collections.Concurrent;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace Approov.Tests;

[Collection("ApproovService")]
public class ApproovServiceConcurrencyTests : IDisposable
{
    public ApproovServiceConcurrencyTests()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    public void Dispose()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    [Fact]
    public async Task Concurrent_Requests_AllSucceed()
    {
        ApproovService.Initialize("dummy-config");
        var tasks = Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
            return ApproovService.UpdateRequestWithApproov(req);
        }));
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(ApproovFetchDecision.ShouldProceed, r.Decision));
    }

}
