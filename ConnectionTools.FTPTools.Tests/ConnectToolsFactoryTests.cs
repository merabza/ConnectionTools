using ConnectionTools.ConnectTools;
using ConnectionTools.CToolsFactory;

namespace ConnectionTools.FTPTools.Tests;

public sealed class ConnectToolsFactoryTests
{
    [Theory]
    [InlineData("ftp://host/root")]
    [InlineData("FTPS://host/root")]
    public void CreateConnectToolsByAddress_FtpSchemes_ReturnsFtpTools(string address)
    {
        Assert.IsType<FtpTools>(Create(address));
    }

    [Theory]
    [InlineData("ssh://host/root")]
    [InlineData("not an address")]
    public void CreateConnectToolsByAddress_OtherAddresses_ReturnsNull(string address)
    {
        Assert.Null(Create(address));
    }

    private static CTools? Create(string address)
    {
        return ConnectToolsFactory.CreateConnectToolsByAddress(
            ConnectToolParameters.Create(address, "user", "pass")!, new RecordingLogger());
    }
}
