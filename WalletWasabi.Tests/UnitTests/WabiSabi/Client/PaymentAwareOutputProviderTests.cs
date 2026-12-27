using NBitcoin;
using System.Linq;
using WabiSabi.Crypto;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Blockchain.TransactionOutputs;
using WalletWasabi.Crypto.Randomness;
using WalletWasabi.Helpers;
using WalletWasabi.Tests.Helpers;
using WalletWasabi.Tests.UnitTests.Mocks;
using WalletWasabi.WabiSabi.Client;
using WalletWasabi.WabiSabi.Client.Batching;
using WalletWasabi.WabiSabi.Client.CredentialDependencies;
using WalletWasabi.WabiSabi.Coordinator;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.WabiSabi.Client;

public class PaymentAwareOutputProviderTests
{
	[Fact]
	public void CreateOutputsForImpossiblePaymentTest()
	{
		var rpc = new MockRpcClient();
		var wallet = new TestWallet("random-wallet", rpc);
		var paymentBatch = new PaymentBatch(new CoinsRegistry());

		using Key key = new();
		paymentBatch.AddPayment(
			key.PubKey.GetAddress(ScriptPubKeyType.Segwit, rpc.Network),
			Money.Coins(101.0001m)); // Too big, non-standard payment which cannot be done.

		var roundParameters = WabiSabiFactory.CreateRoundParameters(new WabiSabiConfig());
		var registeredCoinsEffectiveValues = new[] { Money.Coins(100m) };
		var theirCoinEffectiveValues = new[] { Money.Coins(0.2m), Money.Coins(0.1m), Money.Coins(0.05m), Money.Coins(0.0025m), Money.Coins(0.0001m) };
		var availableVsize = roundParameters.MaxVsizeAllocationPerAlice - Constants.P2wpkhInputVirtualSize;

		var outputProvider = new PaymentAwareOutputProvider(wallet, paymentBatch, () => KeyManager.DefaultMaxWastedDust, RandomnessProviders.Insecure);
		var outputs = outputProvider.GetOutputs(
			roundId: uint256.Zero,
			roundParameters,
			registeredInputs: [],
			registeredCoinsEffectiveValues,
			theirCoinEffectiveValues,
			availableVsize,
			arePaymentsAllowed: true).ToArray();

		var nonAwaredOutputProvider = new OutputProvider(wallet, () => KeyManager.DefaultMaxWastedDust, RandomnessProviders.Insecure);
		var decomposedOutputs = nonAwaredOutputProvider.GetOutputs(
			uint256.Zero,
			roundParameters,
			registeredInputs: [],
			registeredCoinsEffectiveValues,
			theirCoinEffectiveValues,
			availableVsize,
			arePaymentsAllowed: true).ToArray();

		static decimal ToDecimal(TxOut o) => o.Value.ToDecimal(MoneyUnit.BTC);
		Assert.Equal(outputs.Sum(ToDecimal), decomposedOutputs.Sum(ToDecimal));

		// Make sure this doesn't throw
		var vsizes = Enumerable.Repeat(0L, int.MaxValue).Prepend(availableVsize);
		DependencyGraph.ResolveCredentialDependencies(registeredCoinsEffectiveValues, outputs, roundParameters.MiningFeeRate, vsizes, ProtocolConstants.MaxAmountPerAlice, ProtocolConstants.MaxVsizeCredentialValue);
	}

	[Theory]
	[InlineData("0.00484323")]
	[InlineData("0.007")]
	[InlineData("0.007123")]
	[InlineData("0.00555")]
	[InlineData("0.001, 0.001, 0.001, 0.001, 0.001, 0.001")]
	public void CreateOutputsForPaymentsTest(string testData)
	{
		var payments = testData.Split(",").Select(decimal.Parse).ToArray();
		var rpc = new MockRpcClient();
		var wallet = new TestWallet("random-wallet", rpc);
		var paymentBatch = new PaymentBatch(new CoinsRegistry());
		var outputProvider = new PaymentAwareOutputProvider(wallet, paymentBatch, () => KeyManager.DefaultMaxWastedDust, RandomnessProviders.Insecure);

		var roundParameters = WabiSabiFactory.CreateRoundParameters(new WabiSabiConfig());

		var scriptPubKeys = payments.Select(payment =>
		{
			using Key key = new();
			var scriptPubKey = key.PubKey.GetAddress(ScriptPubKeyType.Segwit, rpc.Network);
			paymentBatch.AddPayment(scriptPubKey, Money.Coins(payment));
			return scriptPubKey;
		}).ToArray();

		var registeredCoinsEffectiveValues = new[] { Money.Coins(0.00484323m), Money.Coins(0.003m), Money.Coins(0.00004323m) };
		var totalRegisteredEffectiveValue = registeredCoinsEffectiveValues.Sum().ToDecimal(MoneyUnit.BTC);

		var outputs = outputProvider.GetOutputs(
			roundId: uint256.Zero,
			roundParameters,
			registeredInputs: [],
			registeredCoinsEffectiveValues,
			new[] { Money.Coins(0.2m), Money.Coins(0.1m), Money.Coins(0.05m), Money.Coins(0.0025m), Money.Coins(0.0001m) },
			int.MaxValue,
			arePaymentsAllowed: true).ToArray();

		Assert.All(payments.Take(4).Zip(scriptPubKeys, outputs, (x, y, z) => (Payment: x, Destination: y, Output: z)), x =>
		{
			Assert.Equal(x.Output.ScriptPubKey, x.Destination.ScriptPubKey);
			Assert.Equal(x.Output.Value, Money.Coins(x.Payment));
		});

		Assert.True(outputs.Length >= 2, $"There were {outputs.Length} outputs."); // The rest was decomposed
		Assert.InRange(outputs.Sum(x => x.Value.ToDecimal(MoneyUnit.BTC)),
			totalRegisteredEffectiveValue - 0.00025m,
			totalRegisteredEffectiveValue); // no money was lost
	}

	[Fact]
	public void DoNotCreateOutputsForPaymentsWhenPaymentsAreNotAllowedTest()
	{
		var rpc = new MockRpcClient();
		var wallet = new TestWallet("random-wallet", rpc);
		var paymentBatch = new PaymentBatch(new CoinsRegistry());

		using Key key = new();
		var destination = key.PubKey.GetAddress(ScriptPubKeyType.Segwit, rpc.Network);
		paymentBatch.AddPayment(destination, Money.Coins(0.1m));

		var roundParameters = WabiSabiFactory.CreateRoundParameters(new WabiSabiConfig());
		var registeredCoinsEffectiveValues = new[] { Money.Coins(0.5m) };
		var theirCoinEffectiveValues = new[] { Money.Coins(0.2m), Money.Coins(0.1m), Money.Coins(0.05m) };

		var outputProvider = new PaymentAwareOutputProvider(wallet, paymentBatch, () => KeyManager.DefaultMaxWastedDust, RandomnessProviders.Insecure);
		var outputs = outputProvider.GetOutputs(
			roundId: uint256.Zero,
			roundParameters,
			registeredInputs: [],
			registeredCoinsEffectiveValues,
			theirCoinEffectiveValues,
			availableVsize: 1_000,
			arePaymentsAllowed: false).ToArray();

		// The payment was not registered and it is still waiting for a round where it can be funded.
		Assert.DoesNotContain(outputs, x => x.ScriptPubKey == destination.ScriptPubKey);
		Assert.True(paymentBatch.AreTherePendingPayments);

		// Everything that was registered got decomposed, exactly like a payment-unaware provider does.
		var nonAwaredOutputProvider = new OutputProvider(wallet, () => KeyManager.DefaultMaxWastedDust, RandomnessProviders.Insecure);
		var decomposedOutputs = nonAwaredOutputProvider.GetOutputs(
			uint256.Zero,
			roundParameters,
			registeredInputs: [],
			registeredCoinsEffectiveValues,
			theirCoinEffectiveValues,
			availableVsize: 1_000,
			arePaymentsAllowed: false).ToArray();

		static decimal ToDecimal(TxOut o) => o.Value.ToDecimal(MoneyUnit.BTC);
		Assert.Equal(outputs.Sum(ToDecimal), decomposedOutputs.Sum(ToDecimal));
	}

	[Theory]
	[InlineData(new[] { "0.2", "0.30" }, "0.176", 1_000, 0)] // Not enough money to make any of the payments.
	[InlineData(new[] { "0.1", "0.30" }, "0.176", 1_000, 1)] // It is only possible to make one payment.
	[InlineData(new[] { "0.1", "0.05" }, "0.176", 1_000, 2)] // It is possible to make the two payments.
	[InlineData(new[] { "0.1", "0.05" }, "0.150", 1_000, 1)] // It is only possible to make one payment. Not enough for fees.
	[InlineData(new[] { "0.1", "0.05", "0.025", "0.001", "0.001" }, "0.176", 1_000, 4)] // Four is the maximum number of payments.
	[InlineData(new[] { "0.1", "0.30" }, "0.176", 43 + 31, 1)] // It is only possible to make one payment.
	[InlineData(new[] { "0.1", "0.05" }, "0.176", 43 + 31, 1)] // It is possible to make the two payments.
	[InlineData(new[] { "0.1", "0.05" }, "0.176", 20, 0)] // It is possible to make the two payments.
	[InlineData(new[] { "0.1", "0.05" }, "0.14", 40 + 31, 0)] // Not enough vsize to register the payment and the change.
	public void BestPaymentSetTest(string[] amountsToPay, string availableAmountStr, int availableVsize, int expectedOutputs)
	{
		var roundParameters = WabiSabiFactory.CreateRoundParameters(new WabiSabiConfig());
		var paymentBatch = new PaymentBatch(new CoinsRegistry());

		var payments = amountsToPay.Select(a => (Destination: BitcoinFactory.CreateSegwitAddress(), Amount: Money.Coins(decimal.Parse(a))));
		payments.ToList().ForEach(p => paymentBatch.AddPayment(p.Destination, p.Amount));

		var availableMoney = Money.Coins(decimal.Parse(availableAmountStr));
		var paymentSet = paymentBatch.GetBestPaymentSet(availableMoney, availableVsize, roundParameters, registeredInputs: []);

		Assert.True(paymentSet.TotalAmount < availableMoney);
		Assert.True(paymentSet.TotalVSize < availableVsize);
		Assert.Equal(expectedOutputs, paymentSet.Payments.Count());
	}
}
