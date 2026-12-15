using NBitcoin;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Blockchain.TransactionOutputs;
using WalletWasabi.Blockchain.TransactionProcessing;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Helpers;
using WalletWasabi.Models;
using WalletWasabi.Services;
using WalletWasabi.Tests.Helpers;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.Transactions;

/// <summary>
/// Reproductions of the code review findings on PR #15352.
/// Every test asserts the CORRECT behavior, so a failing test confirms the finding.
/// </summary>
public class TransactionProcessorReviewFindingsTests
{
	private const string Password = "password";

	// Finding 1 (important): a forged tx that spends one of our Taproot coins plus a foreign input
	// undoes our pending no-change payment and makes its other input look spendable.
	[Fact]
	public async Task F1_ForgedTaprootSpendDoesNotUndoOurPendingNoChangePaymentAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var z = Fund(tp, NewTaprootKey(tp, "Z").P2Taproot, Money.Coins(1m), 100);
		var y = Fund(tp, NewTaprootKey(tp, "Y").P2Taproot, Money.Coins(1m), 100);

		var s = Sign(Tx([z.Outpoint, y.Outpoint], (Money.Coins(1.99m), ExternalScript())), [z.Coin, y.Coin], tp.KeyManager);
		var sTx = new SmartTransaction(s, Height.Mempool);
		Assert.True(tp.Process(sTx).IsNews);
		Assert.Equal(sTx.GetHash(), y.SpenderTransaction?.GetHash());

		var forged = Tx([z.Outpoint, RandomOutPoint()], (Money.Coins(0.5m), ExternalScript()));
		tp.Process(new SmartTransaction(forged, Height.Mempool));

		Assert.True(y.IsSpent(), "Y must still be spent by our real payment S.");
		Assert.Equal(sTx.GetHash(), y.SpenderTransaction?.GetHash());
	}

	// Finding 2 (important): during a reorg race, the real conflicting tx is ignored and cached in _aware,
	// so Wallet.Mempool_TransactionReceived never processes it again.
	[Fact]
	public async Task F2_ConflictRejectedBeforeReorgIsHandledIsNotLostAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var key = tp.NewKey("A");
		var payerInput = RandomOutPoint();
		var blockHash = RandomUtils.GetUInt256();
		var c = new SmartTransaction(
			Tx([payerInput], (Money.Coins(1m), key.P2wpkhScript)),
			new Height.ChainHeight(100),
			blockHash);
		tp.Process(c);
		Assert.Single(tp.Coins);

		// The block holding C is reorged out on the network; the payer's conflicting M arrives over P2P
		// before the filters raise ChainReorganized.
		var m = new SmartTransaction(Tx([payerInput], (Money.Coins(0.9m), ExternalScript())), Height.Mempool);
		tp.Process(m);

		// Reorg is handled (same calls as WalletFilterProcessor.ReorgedAsync).
		tp.UndoBlock(new Height.ChainHeight(100));
		store.ReleaseToMempoolFromBlock(blockHash);
		tp.ProcessRejectedAfterReorg();

		// M is relayed again; Wallet.Mempool_TransactionReceived only processes it if not aware.
		if (!tp.IsAware(m.GetHash()))
		{
			tp.Process(new SmartTransaction(m.Transaction, Height.Mempool));
		}

		Assert.Empty(tp.Coins);
	}

	// Finding 3 (pre-existing): a forged tx hides a confirmed, unspent Taproot coin.
	[Fact]
	public async Task F3_ForgedTaprootSpendDoesNotHideConfirmedCoinAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var z = Fund(tp, NewTaprootKey(tp, "Z").P2Taproot, Money.Coins(1m), 100);

		var forged = Tx([z.Outpoint, RandomOutPoint()], (Money.Coins(0.5m), ExternalScript()));
		tp.Process(new SmartTransaction(forged, Height.Mempool));

		Assert.False(z.IsSpent(), "Confirmed Taproot coin must not be spent by an unsigned forged tx.");
		Assert.False(store.TryGetTransaction(forged.GetHash(), out _));
	}

	// Finding 3: our own coinjoin cannot be verified either, but we signed it, so it must still be accepted unconfirmed.
	[Fact]
	public async Task F3b_CoinJoinSignedByUsIsAcceptedUnconfirmedAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var z = Fund(tp, NewTaprootKey(tp, "Z").P2Taproot, Money.Coins(1m), 100);
		var coinjoin = Tx([z.Outpoint, RandomOutPoint()], (Money.Coins(0.9m), tp.NewKey("Out").P2wpkhScript), (Money.Coins(0.9m), ExternalScript()));
		tp.AddSignedByUs(coinjoin.GetHash());

		var result = tp.Process(new SmartTransaction(coinjoin, Height.Mempool));

		Assert.True(result.IsNews);
		Assert.True(z.IsSpent());
		Assert.Single(tp.Coins);
	}

	// Finding 3: after a restart the coinjoin is no longer registered, but it is in our store because we accepted it before.
	[Fact]
	public async Task F3c_UnverifiableTransactionFromOurStoreIsAcceptedAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var z = Fund(tp, NewTaprootKey(tp, "Z").P2Taproot, Money.Coins(1m), 100);
		var coinjoin = new SmartTransaction(
			Tx([z.Outpoint, RandomOutPoint()], (Money.Coins(0.9m), tp.NewKey("Out").P2wpkhScript), (Money.Coins(0.9m), ExternalScript())),
			Height.Mempool);
		store.AddOrUpdate(coinjoin);

		tp.Process(coinjoin);

		Assert.True(z.IsSpent());
	}

	// Finding 4 (pre-existing): undoing a tx does not return our other coins that its descendants spent.
	[Fact]
	public async Task F4_UndoRestoresCoinsSpentByDescendantsAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var foreignInput = RandomOutPoint();
		var p = new SmartTransaction(Tx([foreignInput], (Money.Coins(1m), tp.NewKey("K").P2wpkhScript)), Height.Mempool);
		tp.Process(p);
		var k = Assert.Single(tp.Coins);

		var z = Fund(tp, tp.NewKey("Z").P2wpkhScript, Money.Coins(1m), 100);

		var c = Sign(
			Tx([k.Outpoint, z.Outpoint], (Money.Coins(1.2m), ExternalScript()), (Money.Coins(0.79m), tp.NewKey("Change").P2wpkhScript)),
			[k.Coin, z.Coin],
			tp.KeyManager);
		Assert.True(tp.Process(new SmartTransaction(c, Height.Mempool)).IsNews);
		Assert.True(z.IsSpent());

		// A peer double-spends the foreign input of P.
		tp.Process(new SmartTransaction(Tx([foreignInput], (Money.Coins(0.9m), ExternalScript())), Height.Mempool));

		Assert.DoesNotContain(tp.Coins, x => x.Outpoint == k.Outpoint);
		Assert.False(z.IsSpent(), "Z was spent by C, which was evicted together with P; Z must be spendable again.");
		Assert.Contains(tp.Coins, x => x.Outpoint == z.Outpoint);
	}

	// Finding 4, no-change variant: the evicted descendant stays in the MempoolStore.
	[Fact]
	public async Task F4b_UndoEvictsNoChangeDescendantFromMempoolStoreAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var foreignInput = RandomOutPoint();
		tp.Process(new SmartTransaction(Tx([foreignInput], (Money.Coins(1m), tp.NewKey("K").P2wpkhScript)), Height.Mempool));
		var k = Assert.Single(tp.Coins);
		var z = Fund(tp, tp.NewKey("Z").P2wpkhScript, Money.Coins(1m), 100);

		var c = Sign(Tx([k.Outpoint, z.Outpoint], (Money.Coins(1.99m), ExternalScript())), [k.Coin, z.Coin], tp.KeyManager);
		Assert.True(tp.Process(new SmartTransaction(c, Height.Mempool)).IsNews);

		tp.Process(new SmartTransaction(Tx([foreignInput], (Money.Coins(0.9m), ExternalScript())), Height.Mempool));

		Assert.False(store.MempoolStore.TryGetTransaction(c.GetHash(), out _), "C spends a coin that no longer exists.");
		Assert.False(z.IsSpent());
	}

	// Finding 5 (pre-existing): confirming our own no-change spend treats it as a double spend of itself.
	[Fact]
	public async Task F5_ConfirmingOwnNoChangeSpendIsNotAReplacementAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var z = Fund(tp, tp.NewKey("Z").P2wpkhScript, Money.Coins(1m), 100);
		var s = Sign(Tx([z.Outpoint], (Money.Coins(0.99m), ExternalScript())), [z.Coin], tp.KeyManager);
		var sTx = new SmartTransaction(s, Height.Mempool);
		tp.Process(sTx);

		var result = tp.Process(new SmartTransaction(s, new Height.ChainHeight(101)));

		Assert.False(sTx.IsReplacement, "A normal payment must not be flagged as a replacement.");
		Assert.Empty(result.RestoredCoins);
		Assert.Empty(result.NewlySpentCoins);
		Assert.True(tp.Coins.TryGetTxAmount(s.GetHash(), out var amount));
		Assert.Equal(-Money.Coins(1m), amount);
	}

	// Finding 5, mempool variant: seeing our own no-change spend again flags it as a replacement.
	[Fact]
	public async Task F5b_ReprocessingOwnNoChangeSpendIsNotAReplacementAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var z = Fund(tp, tp.NewKey("Z").P2wpkhScript, Money.Coins(1m), 100);
		var s = Sign(Tx([z.Outpoint], (Money.Coins(0.99m), ExternalScript())), [z.Coin], tp.KeyManager);
		var sTx = new SmartTransaction(s, Height.Mempool);
		tp.Process(sTx);
		tp.Process(new SmartTransaction(s, Height.Mempool));

		Assert.False(sTx.IsReplacement);
	}

	// Finding 6 (pre-existing): a confirmed conflict leaves our other coins spent by the evicted no-change tx.
	[Fact]
	public async Task F6_ConfirmedConflictRestoresOtherInputsOfEvictedSpendAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var y = Fund(tp, tp.NewKey("Y").P2wpkhScript, Money.Coins(1m), 100);
		var z = Fund(tp, tp.NewKey("Z").P2wpkhScript, Money.Coins(1m), 100);

		var s = Sign(Tx([y.Outpoint, z.Outpoint], (Money.Coins(1.99m), ExternalScript())), [y.Coin, z.Coin], tp.KeyManager);
		tp.Process(new SmartTransaction(s, Height.Mempool));

		// Another device spends only Y and it confirms.
		var c = Sign(Tx([y.Outpoint], (Money.Coins(0.99m), ExternalScript())), [y.Coin], tp.KeyManager);
		tp.Process(new SmartTransaction(c, new Height.ChainHeight(101)));

		Assert.False(store.MempoolStore.TryGetTransaction(s.GetHash(), out _));
		Assert.False(z.IsSpent(), "S was evicted, so Z must be spendable again.");
	}

	// Finding 6, duplicates: SuccessfullyDoubleSpentCoins lists every coin once per conflicting tx.
	[Fact]
	public async Task F6b_SuccessfullyDoubleSpentCoinsHasNoDuplicatesAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var x1 = RandomOutPoint();
		var x2 = RandomOutPoint();
		tp.Process(new SmartTransaction(Tx([x1], (Money.Coins(1m), tp.NewKey("A").P2wpkhScript)), Height.Mempool));
		tp.Process(new SmartTransaction(Tx([x2], (Money.Coins(1m), tp.NewKey("B").P2wpkhScript)), Height.Mempool));

		var result = tp.Process(new SmartTransaction(Tx([x1, x2], (Money.Coins(1.9m), ExternalScript())), new Height.ChainHeight(101)));

		Assert.Equal(2, result.SuccessfullyDoubleSpentCoins.Count);
	}

	// Finding 7 (nit): cancelling a no-change payment leaves a stale amount in TransactionAmountsByTxid.
	[Fact]
	public async Task F7_CancellingNoChangePaymentKeepsBalanceRightAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var z = Fund(tp, tp.NewKey("Z").P2wpkhScript, Money.Coins(1m), 100);
		var s = Sign(Tx([z.Outpoint], (Money.Coins(1m), ExternalScript())), [z.Coin], tp.KeyManager);
		tp.Process(new SmartTransaction(s, Height.Mempool));

		var r = Sign(Tx([z.Outpoint], (Money.Coins(0.99m), tp.NewKey("R").P2wpkhScript)), [z.Coin], tp.KeyManager);
		tp.Process(new SmartTransaction(r, Height.Mempool));

		Assert.Equal(Money.Coins(0.99m), tp.Coins.Select(x => x.Amount).Sum());
		Assert.Equal(Money.Coins(0.99m), tp.Coins.GetTotalBalance());
	}

	// Finding 8 (nit): a stale tx loaded from disk is ignored but kept in the MempoolStore.
	[Fact]
	public async Task F8_StaleTxConflictingWithConfirmedIsRemovedFromMempoolStoreAsync()
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var z = Fund(tp, tp.NewKey("Z").P2wpkhScript, Money.Coins(1m), 100);

		// X was saved to disk before the wallet closed.
		var x = new SmartTransaction(Sign(Tx([z.Outpoint], (Money.Coins(0.99m), ExternalScript())), [z.Coin], tp.KeyManager), Height.Mempool);
		store.AddOrUpdate(x);

		// A replacement confirmed while offline; it is processed from the block first.
		var c = Sign(Tx([z.Outpoint], (Money.Coins(0.98m), ExternalScript())), [z.Coin], tp.KeyManager);
		tp.Process(new SmartTransaction(c, new Height.ChainHeight(101)));

		// LoadDummyMempool then processes X.
		tp.Process(x);

		Assert.False(store.MempoolStore.TryGetTransaction(x.GetHash(), out _));
	}

	// Finding 9 (nit): a replacement that conflicts with a parent and its child must not report the parent's coin as restored,
	// whatever the order the conflicting transactions are undone.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task F9_ReplacingParentAndChildDoesNotRestoreRemovedCoinAsync(bool childFirst)
	{
		using var store = await CreateStoreAsync();
		var tp = CreateProcessor(store);

		var x1 = RandomOutPoint();
		var x2 = RandomOutPoint();
		tp.Process(new SmartTransaction(Tx([x1], (Money.Coins(1m), tp.NewKey("A").P2wpkhScript)), Height.Mempool));
		var a = Assert.Single(tp.Coins);

		var child = Sign(Tx([a.Outpoint, x2], (Money.Coins(1.5m), tp.NewKey("B").P2wpkhScript)), [a.Coin], tp.KeyManager);
		Assert.True(tp.Process(new SmartTransaction(child, Height.Mempool)).IsNews);
		Assert.True(a.IsSpent());

		OutPoint[] inputs = childFirst ? [x2, x1] : [x1, x2];
		var result = tp.Process(new SmartTransaction(Tx(inputs, (Money.Coins(1.9m), ExternalScript())), Height.Mempool));

		Assert.Empty(tp.Coins);
		Assert.Contains(result.ReplacedCoins, x => x.Outpoint == a.Outpoint);
		Assert.DoesNotContain(result.RestoredCoins, x => x.Outpoint == a.Outpoint);
	}

	private static HdPubKey NewTaprootKey(TransactionProcessor tp, string label) =>
		tp.KeyManager.GenerateNewKey(label, KeyState.Clean, isInternal: true, ScriptPubKeyType.TaprootBIP86);

	private static SmartCoin Fund(TransactionProcessor tp, Script script, Money amount, uint height)
	{
		var tx = Tx([RandomOutPoint()], (amount, script));
		var result = tp.Process(new SmartTransaction(tx, new Height.ChainHeight(height)));
		return Assert.Single(result.ReceivedCoins);
	}

	private static Transaction Tx(OutPoint[] inputs, params (Money Amount, Script Script)[] outputs)
	{
		var tx = Network.RegTest.CreateTransaction();
		foreach (var input in inputs)
		{
			tx.Inputs.Add(input, Script.Empty, WitScript.Empty);
		}
		foreach (var (amount, script) in outputs)
		{
			tx.Outputs.Add(amount, script);
		}
		return tx;
	}

	private static Transaction Sign(Transaction tx, Coin[] coins, KeyManager keyManager)
	{
		var builder = Network.RegTest.CreateTransactionBuilder();
		foreach (var coin in coins)
		{
			builder.AddKeys(keyManager.GetSecrets(Password, coin.ScriptPubKey).ToArray());
			builder.AddCoins(coin);
		}
		builder.SignTransactionInPlace(tx);
		return tx;
	}

	private static Script ExternalScript()
	{
		using var key = new Key();
		return key.PubKey.GetScriptPubKey(ScriptPubKeyType.Segwit);
	}

	private static OutPoint RandomOutPoint() => new(RandomUtils.GetUInt256(), 0);

	private static async Task<AllTransactionStore> CreateStoreAsync([CallerFilePath] string callerFilePath = "", [CallerMemberName] string callerMemberName = "")
	{
		string dir = System.IO.Path.Combine(Common.GetWorkDir(callerFilePath, callerMemberName), "TransactionStore");
		await IoHelpers.TryDeleteDirectoryAsync(dir);
		AllTransactionStore txStore = new(dir, Network.RegTest);
		await txStore.InitializeAsync();
		return txStore;
	}

	private static TransactionProcessor CreateProcessor(AllTransactionStore store) =>
		new(store, null, KeyManager.CreateNew(out _, Password, Network.Main), Money.Coins(0.0001m), new EventBus());
}
