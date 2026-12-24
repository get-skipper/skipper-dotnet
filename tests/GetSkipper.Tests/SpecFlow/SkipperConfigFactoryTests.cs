using GetSkipper.SpecFlow;
using Xunit;

namespace GetSkipper.Tests.SpecFlow;

public sealed class SpecFlowSkipperConfigFactoryTests
{
    [Fact]
    public void FromEnvironment_ThrowsWhenSpreadsheetIdMissing()
    {
        Environment.SetEnvironmentVariable("SKIPPER_SPREADSHEET_ID", null);
        var ex = Assert.Throws<InvalidOperationException>(() => SkipperConfigFactory.FromEnvironment());
        Assert.Contains("SKIPPER_SPREADSHEET_ID", ex.Message);
    }

    [Fact]
    public void FromEnvironment_ThrowsWhenCredentialsMissing()
    {
        Environment.SetEnvironmentVariable("SKIPPER_SPREADSHEET_ID", "test-id");
        Environment.SetEnvironmentVariable("SKIPPER_CREDENTIALS_FILE", null);
        Environment.SetEnvironmentVariable("SKIPPER_CREDENTIALS_BASE64", null);
        var savedB64 = Environment.GetEnvironmentVariable("GOOGLE_CREDS_B64");
        Environment.SetEnvironmentVariable("GOOGLE_CREDS_B64", null);
        var savedToken = Environment.GetEnvironmentVariable("SKIPPER_ACCESS_TOKEN");
        Environment.SetEnvironmentVariable("SKIPPER_ACCESS_TOKEN", null);

        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => SkipperConfigFactory.FromEnvironment());
            Assert.Contains("GOOGLE_CREDS_B64", ex.Message);

            foreach (var name in new[] { "GOOGLE_CREDS_B64", "SKIPPER_CREDENTIALS_BASE64" })
            {
                Environment.SetEnvironmentVariable(name, "e30=");
                Assert.NotNull(SkipperConfigFactory.FromEnvironment().Credentials);
                Environment.SetEnvironmentVariable(name, null);
            }

            // Keyless CI: the access token stands in for the credentials.
            Environment.SetEnvironmentVariable("SKIPPER_ACCESS_TOKEN", "tok");
            Assert.NotNull(SkipperConfigFactory.FromEnvironment().Credentials);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SKIPPER_ACCESS_TOKEN", savedToken);
            Environment.SetEnvironmentVariable("SKIPPER_SPREADSHEET_ID", null);
            Environment.SetEnvironmentVariable("GOOGLE_CREDS_B64", savedB64);
        }
    }
}
