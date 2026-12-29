using PCRydder;

namespace Tests;

public class SpeedTestTests
{
    [Fact]
    public void Bruker_den_nærmeste_serveren()
    {
        const string json = """
            {"results":[
              {"machine":"a","location":{"city":"Oslo","country":"NO"},"urls":{"ws:///ndt/v7/download":"ws://a/d","wss:///ndt/v7/download":"wss://a/d?access_token=x","wss:///ndt/v7/upload":"wss://a/u?access_token=x"}},
              {"machine":"b","location":{"city":"Stockholm","country":"SE"},"urls":{"wss:///ndt/v7/download":"wss://b/d","wss:///ndt/v7/upload":"wss://b/u"}}]}
            """;
        Assert.Equal(("wss://a/d?access_token=x", "wss://a/u?access_token=x", "Oslo"), SpeedTest.ParseServer(json));
    }

    [Fact]
    public void Sier_fra_når_ingen_server_er_ledig() =>
        Assert.Throws<IOException>(() => SpeedTest.ParseServer("""{"next_request":{"url":"https://example.com"}}"""));

    [Fact]
    public void Regner_om_til_megabit() => Assert.Equal(100, SpeedTest.Mbps(125_000_000, 10_000_000));
}
