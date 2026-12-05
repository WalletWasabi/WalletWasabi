using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.WabiSabi.Client;

namespace WalletWasabi.Blockchain.TransactionBuilding;

public class UnsignedTransactionResult(
	SmartTransaction transaction,
	PSBT psbt,
	Money fee,
	decimal feePercentOfSent,
	Dictionary<HdPubKey, LabelsArray> hdPubKeysWithNewLabels)
{
	public SmartTransaction Transaction { get; } = transaction;
	public PSBT Psbt { get; } = psbt;
	public Money Fee { get; } = fee;
	public decimal FeePercentOfSent { get; } = feePercentOfSent;

	/// <summary>
	/// Signs the PSBT using the provided key chain and returns a signed transaction result.
	/// </summary>
	/// <param name="keyChain">The key chain to use for signing.</param>
	/// <returns>A <see cref="SignedTransactionResult"/> with the signed transaction ready for broadcast.</returns>
	public SignedTransactionResult Sign(IKeyChain keyChain)
	{
		var signedPsbt = keyChain.Sign(Psbt);
		signedPsbt.Finalize();
		var signedTransaction = signedPsbt.ExtractSmartTransaction(Transaction);
		return new SignedTransactionResult(signedTransaction, signedPsbt, this);
	}

	public bool SpendsUnconfirmed => Transaction.WalletInputs.Any(c => !c.Confirmed);
	public bool SpendsCoinjoining => Transaction.WalletInputs.Any(c => c.CoinJoinInProgress);
	public IEnumerable<SmartCoin> InnerWalletOutputs => Transaction.WalletOutputs;
	public IEnumerable<SmartCoin> SpentCoins => Transaction.WalletInputs;

	public Dictionary<HdPubKey, LabelsArray> HdPubKeysWithNewLabels { get; } = hdPubKeysWithNewLabels;

	public IEnumerable<Coin> OuterWalletOutputs
	{
		get
		{
			var outputs = Transaction.Transaction.Outputs;
			var ownOutputIndexes = Transaction.WalletOutputs.Select(x => x.Index).ToHashSet();
			for (uint i = 0; i < outputs.Count; i++)
			{
				if (!ownOutputIndexes.Contains(i))
				{
					yield return new Coin(Transaction.Transaction, i);
				}
			}
		}
	}
}
