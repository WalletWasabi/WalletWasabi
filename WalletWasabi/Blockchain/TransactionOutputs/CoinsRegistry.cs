using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Models;

namespace WalletWasabi.Blockchain.TransactionOutputs;

public class CoinsRegistry : ICoinsView
{
	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private readonly HashSet<SmartCoin> _coins = new();

	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private Dictionary<OutPoint, SmartCoin> OutpointCoinCache { get; } = new();

	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private HashSet<SmartCoin> LatestCoinsSnapshot { get; set; } = new();

	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private bool InvalidateSnapshot { get; set; }

	private readonly Lock _lock = new();

	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private readonly HashSet<SmartCoin> _spentCoins = new();

	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private HashSet<SmartCoin> LatestSpentCoinsSnapshot { get; set; } = new();

	/// <summary>Maps each outpoint to transaction IDs (i.e. txids) that exist thanks to the outpoint.</summary>
	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private Dictionary<OutPoint, uint256> TxidsByInputPrevOuts { get; } = new();

	/// <summary>Maps each txid to smart coins (i.e. UTXOs).</summary>
	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private Dictionary<uint256, HashSet<SmartCoin>> CoinsByTransactionId { get; } = new();

	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private Dictionary<HdPubKey, HashSet<SmartCoin>> CoinsByPubKeys { get; } = new();

	/// <summary>Maps each TXIDs to a balance change that is caused by the corresponding wallet transaction.</summary>
	/// <remarks>Guarded by <see cref="_lock"/>.</remarks>
	private Dictionary<uint256, Money> TransactionAmountsByTxid { get; } = new();

	private CoinsView AsCoinsViewNoLock()
	{
		UpdateSnapshotsNoLock();
		return new CoinsView(LatestCoinsSnapshot);
	}

	private CoinsView AsSpentCoinsViewNoLock()
	{
		UpdateSnapshotsNoLock();
		return new CoinsView(LatestSpentCoinsSnapshot);
	}

	private CoinsView AsCoinsView()
	{
		lock (_lock)
		{
			return AsCoinsViewNoLock();
		}
	}

	private CoinsView AsSpentCoinsView()
	{
		lock (_lock)
		{
			return AsSpentCoinsViewNoLock();
		}
	}

	private void UpdateSnapshotsNoLock()
	{
		if (!InvalidateSnapshot)
		{
			return;
		}

		LatestCoinsSnapshot = _coins.ToHashSet();
		LatestSpentCoinsSnapshot = _spentCoins.ToHashSet();
		InvalidateSnapshot = false;
	}

	public bool TryAdd(SmartCoin coin)
	{
		lock (_lock)
		{
			return TryAddNoLock(coin);
		}
	}

	private bool TryAddNoLock(SmartCoin coin)
	{
		if (_spentCoins.Contains(coin))
		{
			return false;
		}

		bool added = _coins.Add(coin);

		if (!CoinsByPubKeys.TryGetValue(coin.HdPubKey, out HashSet<SmartCoin>? coinsOfPubKey))
		{
			coinsOfPubKey = new();
			CoinsByPubKeys.Add(coin.HdPubKey, coinsOfPubKey);
		}

		coinsOfPubKey.Add(coin);

		if (added)
		{
			OutpointCoinCache[coin.Outpoint] = coin;
			var txid = coin.TransactionId;

			if (!CoinsByTransactionId.TryGetValue(txid, out HashSet<SmartCoin>? hashSet))
			{
				hashSet = new();
				CoinsByTransactionId.Add(txid, hashSet);

				if (!coin.Transaction.Transaction.IsCoinBase)
				{
					// Each prevOut of the transaction contributes to the existence of coins.
					foreach (TxIn input in coin.Transaction.Transaction.Inputs)
					{
						if (!TxidsByInputPrevOuts.TryAdd(input.PrevOut, txid))
						{
							throw new UnreachableException(
								$"Input prevOut '{input.PrevOut}' is already present in the cache.");
						}
					}
				}
			}

			hashSet.Add(coin);

			UpdateTransactionAmountNoLock(txid, coin.Amount);
			InvalidateSnapshot = true;
		}

		return added;
	}

	private IEnumerable<SmartCoin> RemoveNoLock(SmartCoin coin)
	{
		var coinsToRemove = DescendantOfNoLock(coin, includeSelf: true);
		foreach (var toRemove in coinsToRemove)
		{
			if (!_coins.Remove(toRemove))
			{
				_spentCoins.Remove(toRemove);
			}

			var removedCoinOutPoint = toRemove.Outpoint;
			OutpointCoinCache.Remove(removedCoinOutPoint);

			if (CoinsByPubKeys.TryGetValue(toRemove.HdPubKey, out HashSet<SmartCoin>? coinsOfPubKey))
			{
				coinsOfPubKey.Remove(toRemove);

				if (coinsOfPubKey.Count == 0)
				{
					CoinsByPubKeys.Remove(toRemove.HdPubKey);
				}
			}
		}

		foreach (var tx in coinsToRemove.DistinctBy(x => x.TransactionId).Select(x => x.Transaction))
		{
			var txid = tx.GetHash();

			if (!CoinsByTransactionId.TryGetValue(txid, out var coins))
			{
				continue;
			}

			coins.RemoveWhere(x => coinsToRemove.Contains(x));

			if (coins.Count != 0)
			{
				continue;
			}

			if (!CoinsByTransactionId.Remove(txid, out _))
			{
				throw new InvalidOperationException($"Failed to remove '{txid}' from {nameof(CoinsByTransactionId)}.");
			}

			foreach (TxIn input in tx.Transaction.Inputs)
			{
				TxidsByInputPrevOuts.Remove(input.PrevOut);
			}

			if (!TransactionAmountsByTxid.Remove(txid))
			{
				throw new InvalidOperationException($"Failed to remove '{txid}' from {nameof(TransactionAmountsByTxid)}.");
			}
		}

		InvalidateSnapshot = true;
		return coinsToRemove;
	}

	public void Spend(SmartCoin spentCoin, SmartTransaction tx)
	{
		tx.TryAddWalletInput(spentCoin);
		spentCoin.SpenderTransaction = tx;

		lock (_lock)
		{
			if (_coins.Remove(spentCoin))
			{
				InvalidateSnapshot = true;
				_spentCoins.Add(spentCoin);
				UpdateTransactionAmountNoLock(tx.GetHash(), Money.Zero - spentCoin.Amount);
			}
		}
	}

	private void UpdateTransactionAmountNoLock(uint256 txid, Money diff)
	{
		TransactionAmountsByTxid[txid] = TransactionAmountsByTxid.TryGetValue(txid, out Money? current) ? current + diff : diff;
	}

	public void SwitchToUnconfirmFromBlock(ChainHeight blockHeight)
	{
		lock (_lock)
		{
			foreach (SmartCoin coin in _coins)
			{
				if (coin.Height != blockHeight)
				{
					continue;
				}

				var descendantCoins = DescendantOfNoLock(coin, includeSelf: true);
				foreach (var toSwitch in descendantCoins)
				{
					toSwitch.Height = Height.Mempool;
				}
			}
		}
	}

	/// <returns><c>true</c> if the transaction given by the txid contains at least one of our coins (either spent or unspent), <c>false</c> otherwise.</returns>
	public bool IsKnown(uint256 txid)
	{
		lock (_lock)
		{
			return CoinsByTransactionId.ContainsKey(txid);
		}
	}

	public bool TryGetByOutPoint(OutPoint outpoint, [NotNullWhen(true)] out SmartCoin? coin)
	{
		lock (_lock)
		{
			return OutpointCoinCache.TryGetValue(outpoint, out coin);
		}
	}

	public bool TryGetCoinsByInputPrevOut(OutPoint prevOut, [NotNullWhen(true)] out HashSet<SmartCoin>? coins)
	{
		lock (_lock)
		{
			return TryGetCoinsByInputPrevOutNoLock(prevOut, out coins);
		}
	}

	private bool TryGetCoinsByInputPrevOutNoLock(OutPoint prevOut, [NotNullWhen(true)] out HashSet<SmartCoin>? coins)
	{
		if (!TxidsByInputPrevOuts.TryGetValue(prevOut, out uint256? txid))
		{
			coins = null;
			return false;
		}

		return CoinsByTransactionId.TryGetValue(txid, out coins);
	}

	/// <summary>Undoes the transaction and, recursively, the transactions that spend the coins it created.</summary>
	/// <returns>The removed coins, the coins that are unspent again and the ids of every undone transaction.</returns>
	internal (ICoinsView toRemove, ICoinsView toAdd, IReadOnlyList<uint256> undoneTxIds) Undo(uint256 txId)
	{
		lock (_lock)
		{
			var toRemove = new List<SmartCoin>();
			var toAdd = new List<SmartCoin>();
			var undoneTxIds = new List<uint256>();

			UndoNoLock(txId, toRemove, toAdd, undoneTxIds);

			// Undoing a descendant restores the coin it spent, which is removed afterwards with the transaction that created it.
			toAdd.RemoveAll(toRemove.Contains);

			return (new CoinsView(toRemove), new CoinsView(toAdd), undoneTxIds);
		}
	}

	private void UndoNoLock(uint256 txId, List<SmartCoin> toRemove, List<SmartCoin> toAdd, List<uint256> undoneTxIds)
	{
		if (undoneTxIds.Contains(txId))
		{
			return;
		}

		undoneTxIds.Add(txId);

		// First undo the transactions spending the coins this one created, so their other inputs are unspent again.
		// They can spend other coins of ours even if they do not create any.
		var spenderTxIds = AsAllCoinsViewNoLock()
			.CreatedBy(txId)
			.Select(x => x.SpenderTransaction?.GetHash())
			.OfType<uint256>()
			.Distinct()
			.ToList();

		foreach (var spenderTxId in spenderTxIds)
		{
			UndoNoLock(spenderTxId, toRemove, toAdd, undoneTxIds);
		}

		var allCoins = AsAllCoinsViewNoLock();

		// remove recursively the coins created by the transaction
		foreach (SmartCoin createdCoin in allCoins.CreatedBy(txId))
		{
			toRemove.AddRange(RemoveNoLock(createdCoin));
		}

		// destroyed (spent) coins are now (unspent)
		foreach (SmartCoin destroyedCoin in allCoins.SpentBy(txId))
		{
			if (_spentCoins.Remove(destroyedCoin))
			{
				destroyedCoin.SpenderTransaction = null;
				_coins.Add(destroyedCoin);
				toAdd.Add(destroyedCoin);
			}
		}

		// The undone transaction neither creates nor spends our coins anymore, so it does not change the balance.
		// Its entry is already gone if it created coins, but a spend without change still has one.
		if (!CoinsByTransactionId.ContainsKey(txId))
		{
			TransactionAmountsByTxid.Remove(txId);
		}

		InvalidateSnapshot = true;
	}

	public IReadOnlyList<SmartCoin> GetMyInputs(SmartTransaction transaction)
	{
		var myInputs = new List<SmartCoin>();

		lock (_lock)
		{
			foreach (TxIn input in transaction.Transaction.Inputs)
			{
				if (OutpointCoinCache.TryGetValue(input.PrevOut, out SmartCoin? coin))
				{
					myInputs.Add(coin);
				}
			}
		}

		return myInputs;
	}

	/// <returns><c>true</c> if the coin registry contains at least one unspent coin with <paramref name="hdPubKey"/>, <c>false</c> otherwise.</returns>
	public bool HasUnspentCoin(HdPubKey hdPubKey)
	{
		lock (_lock)
		{
			if (CoinsByPubKeys.TryGetValue(hdPubKey, out HashSet<SmartCoin>? coinsOfPubKey))
			{
				return coinsOfPubKey.Any(coin => !coin.IsSpent());
			}

			return false;
		}
	}

	public bool IsUsed(HdPubKey hdPubKey)
	{
		lock (_lock)
		{
			return CoinsByPubKeys.TryGetValue(hdPubKey, out _);
		}
	}

	/// <summary>Gets transaction amount representing change in wallet balance for the wallet the transaction belongs to.</summary>
	/// <returns>The same value as <see cref="TransactionSummary.Amount"/>.</returns>
	public bool TryGetTxAmount(uint256 txid, [NotNullWhen(true)] out Money? amount)
	{
		lock (_lock)
		{
			return TransactionAmountsByTxid.TryGetValue(txid, out amount);
		}
	}

	/// <summary>Gets total balance as a sum of unspent coins.</summary>
	public Money GetTotalBalance()
	{
		lock (_lock)
		{
			// Amount can be hold as a variable that is updated every time to avoid summing it.
			return TransactionAmountsByTxid.Values.Sum();
		}
	}

	public ICoinsView AsAllCoinsView()
	{
		lock (_lock)
		{
			return new CoinsView(AsAllCoinsViewNoLock().ToList());
		}
	}

	private ICoinsView AsAllCoinsViewNoLock() => new CoinsView(AsCoinsViewNoLock().Concat(AsSpentCoinsViewNoLock()).ToList());

	public ICoinsView Available() => AsCoinsView().Available();

	public ICoinsView Confirmed() => AsCoinsView().Confirmed();

	/// <summary>Gets descendant coins of the given coin - i.e. all coins that spent the input coin, all coins that spent those coins, etc.</summary>
	public ICoinsView DescendantOf(SmartCoin coin, bool includeSelf)
	{
		lock (_lock)
		{
			return new CoinsView(DescendantOfNoLock(coin, includeSelf));
		}
	}

	/// <remarks>Callers must acquire <see cref="_lock"/> before calling this method.</remarks>
	private ImmutableArray<SmartCoin> DescendantOfNoLock(SmartCoin coin, bool includeSelf)
	{
		ICoinsView allCoins = AsAllCoinsViewNoLock();

		IEnumerable<SmartCoin> Generator(SmartCoin parentCoin, bool addSelf)
		{
			IEnumerable<SmartCoin> childrenOf = parentCoin.SpenderTransaction is not null
				? allCoins.Where(x => x.TransactionId == parentCoin.SpenderTransaction.GetHash()) // Inefficient.
				: [];

			foreach (var child in childrenOf)
			{
				foreach (var childDescendant in Generator(child, addSelf: false))
				{
					yield return childDescendant;
				}

				yield return child;
			}

			// Return self.
			if (addSelf)
			{
				yield return parentCoin;
			}
		}

		return Generator(coin, addSelf: includeSelf).ToImmutableArray();
	}

	public IEnumerator<SmartCoin> GetEnumerator() => AsCoinsView().GetEnumerator();

	public ICoinsView CreatedBy(uint256 txid) => AsCoinsView().CreatedBy(txid);

	public ICoinsView SpentBy(uint256 txid) => AsSpentCoinsView().SpentBy(txid);

	public Money TotalAmount() => AsCoinsView().TotalAmount();

	public ICoinsView Unconfirmed() => AsCoinsView().Unconfirmed();

	public ICoinsView Unspent() => AsCoinsView().Unspent();

	IEnumerator IEnumerable.GetEnumerator() => AsCoinsView().GetEnumerator();
}
