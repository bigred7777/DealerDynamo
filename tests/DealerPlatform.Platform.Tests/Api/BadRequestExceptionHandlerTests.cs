using System.Text.Json;
using DealerPlatform.Api.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Account recovery final fix S2: <see cref="BadRequestExceptionHandler"/> answers a request the framework could not read with its own 4xx
/// status (else 400), a fixed detail and never the exception's text; any other exception is left to the 500 handler. Unit level: a 413 or 408
/// from Kestrel cannot be provoked through the test server, so the mapping is pinned here (the endpoint cases are in OpsPeopleTests).
/// </summary>
public sealed class BadRequestExceptionHandlerTests
{
    private const string Secret = "Failed to read parameter \"PeopleReasonRequest body\" from the request body as JSON: reason-secret";

    private static async Task<(bool Handled, int Status, JsonElement? Body)> HandleAsync(Exception exception)
    {
        await using var services = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        using var body = new MemoryStream();
        context.Response.Body = body;
        var handled = await new BadRequestExceptionHandler().TryHandleAsync(context, exception, CancellationToken.None);
        if (!handled)
            return (false, context.Response.StatusCode, null);
        var text = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.DoesNotContain("reason-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PeopleReasonRequest", text, StringComparison.Ordinal);
        return (true, context.Response.StatusCode, JsonDocument.Parse(text).RootElement.Clone());
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest, StatusCodes.Status400BadRequest, "validation-failed")]
    [InlineData(StatusCodes.Status413PayloadTooLarge, StatusCodes.Status413PayloadTooLarge, "payload-too-large")]
    [InlineData(StatusCodes.Status415UnsupportedMediaType, StatusCodes.Status415UnsupportedMediaType, "validation-failed")]
    [InlineData(StatusCodes.Status408RequestTimeout, StatusCodes.Status408RequestTimeout, "validation-failed")]
    [InlineData(StatusCodes.Status500InternalServerError, StatusCodes.Status400BadRequest, "validation-failed")]
    [InlineData(StatusCodes.Status302Found, StatusCodes.Status400BadRequest, "validation-failed")]
    public async Task A_bad_request_answers_its_own_4xx_or_400_with_the_fixed_detail_and_never_its_message(int thrown, int expected, string type)
    {
        var (handled, status, body) = await HandleAsync(new BadHttpRequestException(Secret, thrown));
        Assert.True(handled);
        Assert.Equal(expected, status);
        Assert.Equal("https://dealer-platform/errors/" + type, body!.Value.GetProperty("type").GetString());
        Assert.Equal(BadRequestExceptionHandler.Detail, body.Value.GetProperty("detail").GetString());
        Assert.Equal(expected, body.Value.GetProperty("status").GetInt32());
        Assert.False(body.Value.TryGetProperty("errors", out _));
    }

    [Fact]
    public async Task Any_other_exception_is_left_to_the_server_error_handler()
    {
        Assert.False((await HandleAsync(new InvalidOperationException(Secret))).Handled);
        Assert.False((await HandleAsync(new JsonException(Secret))).Handled);
    }
}
