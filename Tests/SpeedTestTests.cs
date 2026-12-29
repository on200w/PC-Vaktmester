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

    [Theory]
    [InlineData("203.0.113.77", "203.0.113.0/24")]
    [InlineData("2001:db8:12:3456::1", "2001:db8:12::/48")]
    public void Sender_bare_nettet_til_oppslag(string address, string expected) =>
        Assert.Equal(expected, SpeedTest.Network(System.Net.IPAddress.Parse(address)));

    [Theory]
    [InlineData("""{"data":{"asns":[{"asn":2119,"holder":"TELENOR-NORGE-AS Telenor Norge AS"}]}}""", "Telenor Norge AS")]
    [InlineData("""{"data":{"asns":[{"asn":13335,"holder":"CLOUDFLARENET - Cloudflare, Inc."}]}}""", "Cloudflare, Inc.")]
    [InlineData("""{"data":{"asns":[{"asn":1,"holder":"EKSEMPEL"}]}}""", "EKSEMPEL")]
    [InlineData("""{"data":{"asns":[]}}""", null)]
    public void Leser_navnet_på_leverandøren(string json, string? expected) => Assert.Equal(expected, SpeedTest.ParseProvider(json));

    [Theory]
    [InlineData(190, 190, 6.0, new[] { 5, 5, 5, 5 })]
    [InlineData(100, 2, 80.0, new[] { 4, 3, 5, 3 })]
    [InlineData(0.5, 0.2, null, new[] { 1, 1, 1, 1 })]
    public void Karakterer_følger_fart_og_svartid(double down, double up, double? ping, int[] expected) =>
        Assert.Equal(expected, SpeedTest.Rate(new(down, up, ping, null, null, "", null, null)).Select(r => r.Score));
}
