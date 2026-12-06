namespace jkcnsl_cache.Tests.PublicApi;

public class NicovideoAuthTests
{
    // Cookie にできない値は、通信する前にエラーとして返す（以前は CookieException で 500 になっていた）
    [Theory]
    [InlineData("abc;def")]
    [InlineData("abc,def")]
    public async Task Login_InvalidTrustedDeviceToken_ReturnsErrorWithoutThrowing(string token)
    {
        var result = await NicovideoAuth.LoginAsync("user@example.com", "password", token, CancellationToken.None);
        Assert.NotNull(result.Error);
        Assert.Null(result.UserSession);
    }
}
