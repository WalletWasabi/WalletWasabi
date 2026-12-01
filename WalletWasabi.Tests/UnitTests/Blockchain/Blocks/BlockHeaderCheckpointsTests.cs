using NBitcoin;
using WalletWasabi.Blockchain.BlockFilters;
using WalletWasabi.Blockchain.Blocks;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.Blockchain.Blocks;

/// <summary>
/// Tests for <see cref="BlockHeaderCheckpoints"/>.
/// </summary>
public class BlockHeaderCheckpointsTests
{
	[Theory]
	[InlineData("Main")]
	[InlineData("TestNet")]
	[InlineData("RegTest")]
	[InlineData("Signet")]
	public void GetCheckpoint(string networkName)
	{
		var network = networkName switch
		{
			"Main" => Network.Main,
			"TestNet" => Network.TestNet,
			"RegTest" => Network.RegTest,
			"Signet" => Bitcoin.Instance.Signet,
			_ => throw new ArgumentOutOfRangeException(nameof(networkName))
		};

		foreach (var checkpoint in FilterCheckpoints.GetCheckpointsByNetwork(network))
		{
			var checkpointHeight = checkpoint.Header.Height.Height;
			var headerCheckpoint = BlockHeaderCheckpoints.GetCheckpoint(network, checkpointHeight);

			Assert.Equal(0u, headerCheckpoint.Height % 2016);
			Assert.InRange(headerCheckpoint.Height, checkpointHeight - checkpointHeight % 2016, checkpointHeight);
			Assert.True(headerCheckpoint.Header.CheckProofOfWork());

			if (headerCheckpoint.Height == checkpointHeight)
			{
				Assert.Equal(checkpoint.Header.BlockHash, headerCheckpoint.Header.GetHash());
			}
		}
	}
}
