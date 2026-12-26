using NBitcoin;
using WalletWasabi.Coordinator.WabiSabi;
using WalletWasabi.Tests.Helpers;
using WalletWasabi.WabiSabi.Models.MultipartyTransaction;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.WabiSabi.Backend;

/// <summary>
/// Tests for the output the coordinator adds to hold the amount the participants could not decompose.
/// </summary>
public class CoordinatorOutputTests
{
	[Fact]
	public void CreateOutputAboveMaxRegistrableAmount()
	{
		// The maximum limits what a participant can register, not what the participants leave to the coordinator.
		var parameters = WabiSabiFactory.CreateRoundParameters(new() { MaxRegistrableAmount = Money.Coins(1m) });
		var (coin1, ownershipProof1) = WabiSabiFactory.CreateCoinWithOwnershipProof(amount: Money.Coins(1m));
		var (coin2, ownershipProof2) = WabiSabiFactory.CreateCoinWithOwnershipProof(amount: Money.Coins(1m));
		var coinjoin = new ConstructionState(parameters)
			.AddInput(coin1, ownershipProof1, WabiSabiFactory.CreateCommitmentData())
			.AddInput(coin2, ownershipProof2, WabiSabiFactory.CreateCommitmentData())
			.AddOutput(new TxOut(Money.Coins(0.5m), BitcoinFactory.CreateScript()));
		var coordinatorScript = BitcoinFactory.CreateScript();

		var withCoordinatorOutput = Arena.AddCoordinationFee(WabiSabiFactory.CreateRound(parameters), coinjoin, coordinatorScript);

		Assert.True(GetCoordinatorOutput(withCoordinatorOutput, coordinatorScript).Value > parameters.AllowedOutputAmounts.Max);
	}

	private static TxOut GetCoordinatorOutput(ConstructionState coinjoin, Script coordinatorScript) =>
		Assert.Single(coinjoin.Outputs, x => x.ScriptPubKey == coordinatorScript);
}
