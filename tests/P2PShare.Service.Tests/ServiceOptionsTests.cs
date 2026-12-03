using P2PShare.Service;

namespace P2PShare.Service.Tests;

public class ServiceOptionsTests
{
    private static string? NoEnvironment(string _) => null;

    [Fact]
    public void By_default_it_listens_on_this_machine_only()
    {
        var options = ServiceOptions.Parse(Array.Empty<string>(), NoEnvironment);

        Assert.Equal(new[] { ServiceOptions.DefaultUrl }, options.Urls);
        Assert.False(options.AllowInsecureRemote);
    }

    [Theory]
    [InlineData("http://127.0.0.1:7000")]
    [InlineData("http://localhost:7000")]
    [InlineData("http://[::1]:7000")]
    [InlineData("https://0.0.0.0:7443")]
    [InlineData("https://files.example.org:7443")]
    [InlineData("http://127.0.0.1:7000;https://0.0.0.0:7443")]
    public void Addresses_that_are_safe_are_accepted(string urls) =>
        Assert.NotEmpty(ServiceOptions.Parse(new[] { "--urls", urls }, NoEnvironment).Urls);

    [Theory]
    [InlineData("http://0.0.0.0:7000")]
    [InlineData("http://[::]:7000")]
    [InlineData("http://*:7000")]
    [InlineData("http://+:7000")]
    [InlineData("http://192.168.1.20:7000")]
    [InlineData("http://files.example.org:7000")]
    [InlineData("http://127.0.0.1:7000;http://0.0.0.0:7001")]
    public void Plain_http_on_a_network_address_is_refused(string urls)
    {
        var ex = Assert.Throws<ArgumentException>(() => ServiceOptions.Parse(new[] { "--urls", urls }, NoEnvironment));

        Assert.Contains("unprotected", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_owner_can_accept_plain_http_when_something_else_provides_the_encryption()
    {
        var options = ServiceOptions.Parse(new[] { "--urls", "http://0.0.0.0:7000", "--allow-insecure-remote" }, NoEnvironment);

        Assert.True(options.AllowInsecureRemote);
    }

    [Fact]
    public void The_environment_can_set_the_address_and_the_command_line_wins()
    {
        string? Env(string name) => name == ServiceOptions.UrlsEnvironmentVariable ? "http://127.0.0.1:7100" : null;

        Assert.Equal(new[] { "http://127.0.0.1:7100" }, ServiceOptions.Parse(Array.Empty<string>(), Env).Urls);
        Assert.Equal(new[] { "http://127.0.0.1:7200" }, ServiceOptions.Parse(new[] { "--urls", "http://127.0.0.1:7200" }, Env).Urls);
    }

    [Theory]
    [InlineData("--nonsense")]
    [InlineData("--urls")]
    [InlineData("--help")]
    public void Unknown_options_and_missing_values_are_explained(string argument) =>
        Assert.Throws<ArgumentException>(() => ServiceOptions.Parse(new[] { argument }, NoEnvironment));

    [Theory]
    [InlineData("ftp://127.0.0.1:21")]
    [InlineData("not a url")]
    public void Anything_that_is_not_a_web_address_is_refused(string urls) =>
        Assert.Throws<ArgumentException>(() => ServiceOptions.Parse(new[] { "--urls", urls }, NoEnvironment));

    [Fact]
    public void Printing_the_token_is_an_option()
    {
        Assert.True(ServiceOptions.Parse(new[] { "--print-token" }, NoEnvironment).PrintToken);
    }
}
