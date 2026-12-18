using WalletWasabi.Blockchain.Analysis;
using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.Mempool;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Cache;
using WalletWasabi.Models;
using WalletWasabi.Services;

namespace WalletWasabi.Blockchain.TransactionProcessing;

public class TransactionProcessor(
	AllTransactionStore transactionStore,
	MempoolService? mempoolService,
	KeyManager keyManager,
	Money dustThreshold,
	EventBus eventBus)
{
	/// <remarks>Intentionally, <c>static</c> to avoid modifying smart transactions from multiple threads.</remarks>
	private static object Lock { get; } = new();

	private static readonly TimeSpan AwareExpiration = TimeSpan.FromMinutes(30);

	public AllTransactionStore TransactionStore { get; } = transactionStore;
	private readonly MemoryCache<uint256, bool> _aware = new(AwareExpiration);

	private static readonly TimeSpan SignedByUsExpiration = TimeSpan.FromHours(1);

	/// <summary>
	/// Transactions we signed but whose Taproot inputs of ours cannot be verified because they also have foreign inputs (our coinjoins).
	/// Once processed they are in the transaction store, so they only have to be remembered until they arrive.
	/// </summary>
	private readonly MemoryCache<uint256, bool> _signedByUs = new(SignedByUsExpiration);

	private const int MaxRejectedForConfirmedConflict = 1_000;

	/// <summary>
	/// Unconfirmed transactions ignored because they conflict with a confirmed transaction. The block of that transaction can be
	/// reorged out, and peers do not relay them again, so they are processed again after a reorg.
	/// </summary>
	/// <remarks>Guarded by <see cref="Lock"/>.</remarks>
	private readonly Dictionary<uint256, (SmartTransaction Transaction, DateTimeOffset ExpiresAt)> _rejectedForConfirmedConflict = new();

	public KeyManager KeyManager { get; } = keyManager;

	public CoinsRegistry Coins { get; } = new();
	public Money DustThreshold { get; } = dustThreshold;

	public IEnumerable<ProcessedResult> Process(IEnumerable<SmartTransaction> txs)
	{
		var results = new List<ProcessedResult>();

		lock (Lock)
		{
			foreach (var tx in txs)
			{
				results.Add(ProcessNoLock(tx));
			}
		}

		foreach (var result in results.Where(x => x.IsNews))
		{
			eventBus.Publish(new WalletRelevantTransactionProcessed(KeyManager.WalletName, result));
		}

		return results;
	}

	public IEnumerable<ProcessedResult> Process(params SmartTransaction[] txs)
		=> Process(txs as IEnumerable<SmartTransaction>);

	/// <summary>
	/// Registers a transaction we signed (a coinjoin), so it is accepted unconfirmed although the signatures of
	/// our Taproot inputs cannot be verified.
	/// </summary>
	public void AddSignedByUs(uint256 txId)
	{
		_signedByUs.TryAdd(txId, true, SignedByUsExpiration);
	}

	/// <summary>
	/// Was the transaction already processed by the transaction processor?
	/// </summary>
	public bool IsAware(uint256 tx)
	{
		lock (Lock)
		{
			return _aware.TryGet(tx, out _);
		}
	}

	public ProcessedResult Process(SmartTransaction tx)
	{
		ProcessedResult result;
		lock (Lock)
		{
			_aware.TryAdd(tx.GetHash(), true, AwareExpiration);
			result = ProcessNoLock(tx);
		}

		if (result.IsNews)
		{
			eventBus.Publish(new WalletRelevantTransactionProcessed(KeyManager.WalletName, result));
		}

		return result;
	}

	private ProcessedResult ProcessNoLock(SmartTransaction tx)
	{
		var result = new ProcessedResult(tx);

		// We do not care about non-witness transactions for other than mempool cleanup.
		if (!tx.Transaction.SegWitInvolved())
		{
			return result;
		}

		uint256 txId = tx.GetHash();
		var myInputs = Coins.GetMyInputs(tx);

		// Reject what consensus rejects (duplicate inputs, for example) before it can corrupt the coins registry.
		// Most relayed transactions are not ours, so only pay for the check when the transaction touches the wallet.
		if (!tx.Confirmed && TouchesWallet(tx.Transaction, myInputs) && tx.Transaction.Check() != TransactionCheckResult.Success)
		{
			return result;
		}

		// Unconfirmed transactions come from untrusted peers, so never let one spend our coins without our signatures.
		// Context: https://github.com/spesmilo/electrum/security/advisories/GHSA-6jp4-8v48-cc5v
		var signatureCheck = tx.Confirmed ? SignatureCheck.Valid : CheckSignatures(tx.Transaction, myInputs);
		if (signatureCheck == SignatureCheck.Invalid)
		{
			return result;
		}

		// Anyone can forge a transaction with our Taproot coins next to a foreign input, because we cannot verify that signature.
		// Only accept it unconfirmed when we signed it, or accepted it before (it is in our store, e.g. after a restart).
		if (signatureCheck == SignatureCheck.Unverifiable && !_signedByUs.TryGet(txId, out _) && !TransactionStore.TryGetTransaction(txId, out _))
		{
			return result;
		}

		// If we already have the transaction, then let's work on that.
		if (mempoolService?.TryGetFromBroadcastStore(txId, out var foundEntry) is true)
		{
			// If we already have the transaction in the broadcast store, then let's work on that.
			foundEntry.Transaction.TryUpdate(tx);
			tx = foundEntry.Transaction;
			result = new ProcessedResult(tx);
		}

		if (TransactionStore.TryGetTransaction(txId, out var foundTx))
		{
			foundTx.TryUpdate(tx);
			tx = foundTx;
			result = new ProcessedResult(tx);
		}

		if (!tx.Transaction.IsCoinBase && !Coins.IsKnown(txId)) // Transactions we already have and processed would be "double spends" but they shouldn't.
		{
			var doubleSpentSpenders = new List<SmartCoin>();
			var doubleSpentCoins = new List<SmartCoin>();
			foreach (var txIn in tx.Transaction.Inputs)
			{
				if (Coins.TryGetCoinsByInputPrevOut(txIn.PrevOut, out var coins))
				{
					doubleSpentSpenders.AddRange(coins);
				}

				if (Coins.TryGetByOutPoint(txIn.PrevOut, out var coin) && coin.IsSpent())
				{
					doubleSpentCoins.Add(coin);
				}
			}

			var doubleSpentTransactions = doubleSpentCoins.Select(x => x.SpenderTransaction!).Concat(doubleSpentSpenders.Select(x => x.Transaction)).ToHashSet();

			// A transaction with no outputs of ours is not "known" by the registry, but it is still not a double spend of itself.
			doubleSpentTransactions.RemoveWhere(x => x.GetHash() == txId);

			// An unconfirmed transaction cannot replace or double-spend an already-confirmed transaction.
			if (!tx.Confirmed && doubleSpentTransactions.Any(x => x.Confirmed))
			{
				// It can be a stale transaction loaded from disk, which is no longer valid.
				TransactionStore.MempoolStore.TryRemove(txId, out _);
				RememberRejectedForConfirmedConflictNoLock(tx);
				return result;
			}

			if (doubleSpentTransactions.Count > 0)
			{
				tx.SetReplacement();
			}

			var undoneTxIds = new HashSet<uint256>();
			if (tx.Height == Height.Mempool)
			{
				// if the received transaction is spending at least one input already
				// spent by a previous unconfirmed transaction then it is not considered a double
				// spending transaction but a replacement transaction.
				foreach (var replacedTxId in doubleSpentTransactions.Select(x => x.GetHash()))
				{
					// Undo the replaced transactions by removing the coins they created (if other coin
					// spends it, remove that too and so on) and restoring those that they replaced.
					// After undoing the replaced transactions it will process the replacement transaction.
					var (replaced, restored, undone) = Coins.Undo(replacedTxId);
					undoneTxIds.UnionWith(undone);

					result.ReplacedCoins.AddRange(replaced);
					result.RestoredCoins.AddRange(restored);
				}
			}
			else // new confirmation always enjoys priority
			{
				// Every unconfirmed transaction that conflicts with a confirmed one is invalid now, so undo all of them.
				// That also returns their other inputs, which are spendable again.
				var isDoubleSpend = false;
				foreach (var doubleSpentTx in doubleSpentTransactions)
				{
					var unconfirmedDoubleSpentTxId = doubleSpentTx.GetHash();
					var isReplacement = TransactionStore.MempoolStore.TryGetTransaction(unconfirmedDoubleSpentTxId, out var replacedTx) && replacedTx.IsReplacement;
					var (replaced, restored, undone) = Coins.Undo(unconfirmedDoubleSpentTxId);
					undoneTxIds.UnionWith(undone);
					result.RestoredCoins.AddRange(restored);

					if (isReplacement)
					{
						result.ReplacedCoins.AddRange(replaced);
					}
					else
					{
						isDoubleSpend = true;
					}
				}

				if (isDoubleSpend)
				{
					result.SuccessfullyDoubleSpentCoins.AddRange(doubleSpentSpenders.Distinct());
				}
			}

			// Undoing a child first restores the coin that undoing its parent then removes.
			result.RestoredCoins.RemoveAll(c => result.ReplacedCoins.Contains(c));

			// The undone transactions include their descendants, which can be spends without outputs of ours.
			foreach (var replacedTransactionId in doubleSpentTransactions.Select(x => x.GetHash()).Concat(undoneTxIds))
			{
				TransactionStore.MempoolStore.TryRemove(replacedTransactionId, out _);
			}
		}

		for (var i = 0U; i < tx.Transaction.Outputs.Count; i++)
		{
			// If transaction received to any of the wallet keys:
			var output = tx.Transaction.Outputs[i];
			if (KeyManager.TryGetKeyForScriptPubKey(output.ScriptPubKey, out HdPubKey? foundKey))
			{
				if (!foundKey.IsInternal)
				{
					tx.Labels = LabelsArray.Merge(tx.Labels, foundKey.Labels);
				}

				var couldBeDustAttack = CanBeConsideredDustAttack(output, foundKey, myInputs.Any());
				KeyManager.SetKeyState(KeyState.Used, foundKey);
				if (couldBeDustAttack)
				{
					result.ReceivedDusts.Add(output);
					continue;
				}

				SmartCoin newCoin = new(tx, i, foundKey);

				result.ReceivedCoins.Add(newCoin);

				// If we did not have it.
				if (Coins.TryAdd(newCoin))
				{
					result.NewlyReceivedCoins.Add(newCoin);
				}
				else // If we had this coin already.
				{
					if (newCoin.Height != Height.Mempool) // Update the height of this old coin we already had.
					{
						if (Coins.AsAllCoinsView().TryGetByOutPoint(new OutPoint(txId, i), out var oldCoin)) // Just to be sure, it is a concurrent collection.
						{
							result.NewlyConfirmedReceivedCoins.Add(newCoin);
							oldCoin.Height = newCoin.Height;
						}
					}
				}
			}
		}

		// If spends any of our coin
		foreach (var coin in myInputs)
		{
			var alreadyKnown = coin.SpenderTransaction == tx;
			result.SpentCoins.Add(coin);
			Coins.Spend(coin, tx);
			mempoolService?.TrySpend(coin, tx);
			result.RestoredCoins.Remove(coin);

			if (!alreadyKnown)
			{
				result.NewlySpentCoins.Add(coin);
			}

			if (tx.Confirmed)
			{
				result.NewlyConfirmedSpentCoins.Add(coin);
			}
		}

		if (tx.WalletInputs.Count != 0 || tx.WalletOutputs.Count != 0)
		{
			TransactionStore.AddOrUpdate(tx);
		}

		BlockchainAnalyzer.Analyze(result.Transaction);
		SyncAnonScoresFromSharedTransaction(result.Transaction);

		return result;
	}

	/// <summary>
	/// Every loaded wallet shares a single transaction store, hence the same <see cref="SmartTransaction"/>
	/// instances. <see cref="SmartTransaction.WalletOutputs"/> is a set keyed by outpoint
	/// (<see cref="SmartCoin"/> equality is outpoint-only), so when the same wallet is loaded more than once
	/// only the first instance's coin is kept there and gets its anonymity set calculated by the
	/// <see cref="BlockchainAnalyzer"/>. The other instances' <see cref="HdPubKey"/> objects for the very same
	/// output are never analyzed and keep the <see cref="HdPubKey.DefaultHighAnonymitySet"/> sentinel
	/// (<see cref="int.MaxValue"/>), which makes the coin look fully private and silently excludes it from
	/// coinjoins. Copy the calculated value onto this wallet's own key.
	/// <remarks>Context: https://github.com/WalletWasabi/WalletWasabi/issues/7453</remarks>
	/// </summary>
	private void SyncAnonScoresFromSharedTransaction(SmartTransaction tx)
	{
		foreach (var representative in tx.WalletOutputs)
		{
			if (KeyManager.TryGetKeyForScriptPubKey(representative.ScriptPubKey, out HdPubKey? ownKey)
				&& !ReferenceEquals(ownKey, representative.HdPubKey))
			{
				ownKey.SetAnonymitySet(representative.AnonymitySet);
			}
		}
	}

	/// <returns><c>true</c> if the transaction spends our coins, conflicts with one of our transactions or pays to our keys.</returns>
	private bool TouchesWallet(Transaction tx, IReadOnlyList<SmartCoin> myInputs) =>
		myInputs.Count != 0
		|| tx.Inputs.Any(input => Coins.TryGetCoinsByInputPrevOut(input.PrevOut, out _))
		|| tx.Outputs.Any(output => KeyManager.TryGetKeyForScriptPubKey(output.ScriptPubKey, out _));

	private enum SignatureCheck
	{
		Valid,
		Invalid,

		/// <summary>The transaction spends Taproot coins of ours next to foreign inputs, so their signatures cannot be verified.</summary>
		Unverifiable
	}

	private static SignatureCheck CheckSignatures(Transaction tx, IReadOnlyList<SmartCoin> myInputs)
	{
		var myCoins = myInputs.DistinctBy(x => x.Outpoint).ToDictionary(x => x.Outpoint, x => x.Coin);
		var allInputsAreMine = tx.Inputs.All(x => myCoins.ContainsKey(x.PrevOut));
		var precomputedData = allInputsAreMine
			? tx.PrecomputeTransactionData(tx.Inputs.Select(x => myCoins[x.PrevOut].TxOut).ToArray())
			: tx.PrecomputeTransactionData();

		var check = SignatureCheck.Valid;
		foreach (var input in tx.Inputs.AsIndexedInputs())
		{
			if (!myCoins.TryGetValue(input.PrevOut, out var coin))
			{
				continue;
			}

			// Taproot signatures commit to every spent output, so we can only verify them when all the inputs are ours.
			// We never RBF a transaction with foreign inputs, so skipping those cannot trick us into signing a payment.
			if (!allInputsAreMine && coin.ScriptPubKey.IsScriptType(ScriptType.Taproot))
			{
				check = SignatureCheck.Unverifiable;
			}
			else if (!input.VerifyScript(coin, ScriptVerify.Standard, precomputedData, out _))
			{
				return SignatureCheck.Invalid;
			}
		}

		return check;
	}

	private bool CanBeConsideredDustAttack(TxOut output, HdPubKey hdPubKey, bool weAreAmongTheSender) =>
		output.Value <= DustThreshold // the value received is under the dust threshold
		&& !weAreAmongTheSender // we are not one of the senders (it is not a self-spending tx or coinjoin)
		&& Coins.IsUsed(hdPubKey); // the destination address has already been used (address reuse)

	public void UndoBlock(ChainHeight blockHeight)
	{
		Coins.SwitchToUnconfirmFromBlock(blockHeight);
	}

	/// <summary>
	/// Processes again the unconfirmed transactions that were ignored because they conflicted with a confirmed transaction.
	/// Call it after a reorg, once the transactions of the invalid block are unconfirmed again.
	/// </summary>
	public IEnumerable<ProcessedResult> ProcessRejectedAfterReorg()
	{
		List<SmartTransaction> txs;
		lock (Lock)
		{
			var now = DateTimeOffset.UtcNow;
			txs = _rejectedForConfirmedConflict.Values.Where(x => x.ExpiresAt > now).Select(x => x.Transaction).ToList();
			_rejectedForConfirmedConflict.Clear();
		}

		// The ones that still conflict with a confirmed transaction are remembered again.
		return Process(txs);
	}

	private void RememberRejectedForConfirmedConflictNoLock(SmartTransaction tx)
	{
		var now = DateTimeOffset.UtcNow;
		foreach (var expired in _rejectedForConfirmedConflict.Where(x => x.Value.ExpiresAt <= now).Select(x => x.Key).ToList())
		{
			_rejectedForConfirmedConflict.Remove(expired);
		}

		if (_rejectedForConfirmedConflict.Count < MaxRejectedForConfirmedConflict)
		{
			_rejectedForConfirmedConflict[tx.GetHash()] = (tx, now + AwareExpiration);
		}
	}
}
