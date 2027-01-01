using NBitcoin.Protocol;
using System.Linq;
using WalletWasabi.Services.NodesManagement;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.Services;

/// <summary>
/// Tests for the questions <see cref="P2pConnectionManager"/> asks the DNS seeds.
/// </summary>
public class DnsSeedQueriesTests
{
	private static readonly string[] SeedHosts = ["seed.example.org", "dnsseed.example.net"];

	/// <summary>
	/// Tor returns one address per query, so every DNS seed is asked four times: twice for any node
	/// and twice for nodes that serve compact filters.
	/// </summary>
	[Fact]
	public void DnsSeedQueriesOverTor()
	{
		var queries = P2pConnectionManager.GetDnsSeedQueries(SeedHosts, overTor: true).ToArray();

		Assert.Equal(8, queries.Length);
		foreach (var host in SeedHosts)
		{
			Assert.Equal(2, queries.Count(x => x == host));
			Assert.Equal(2, queries.Count(x => x == $"x49.{host}"));
		}
	}

	/// <summary>
	/// Without Tor one query returns many addresses, so every DNS seed is asked once for any node
	/// and once for nodes that serve compact filters.
	/// </summary>
	[Fact]
	public void DnsSeedQueriesWithoutTor()
	{
		var queries = P2pConnectionManager.GetDnsSeedQueries(SeedHosts, overTor: false).ToArray();

		string[] expected = ["seed.example.org", "x49.seed.example.org", "dnsseed.example.net", "x49.dnsseed.example.net"];
		Assert.Equal(expected, queries);
	}

	/// <summary>
	/// The prefix stands for the service bits a DNS seed filters by: NODE_NETWORK (1), NODE_WITNESS (8)
	/// and NODE_COMPACT_FILTERS (64).
	/// </summary>
	[Fact]
	public void DnsSeedPrefixNamesTheServiceBits()
	{
		var services = NodeServices.Network | NodeServices.NODE_WITNESS | NodeServices.NODE_COMPACT_FILTERS;
		var query = P2pConnectionManager.GetDnsSeedQueries(["seed.example.org"], overTor: false).Last();

		Assert.Equal($"x{(ulong)services:x}.seed.example.org", query);
	}
}
