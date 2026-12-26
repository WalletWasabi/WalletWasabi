using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.Transactions;

namespace WalletWasabi.Blockchain.TransactionBuilding;

public class SignedTransactionResult(
	SmartTransaction transaction,
	PSBT psbt,
	UnsignedTransactionResult unsignedResult)
{
	public SmartTransaction Transaction { get; } = transaction;
	public PSBT Psbt { get; } = psbt;
	private UnsignedTransactionResult UnsignedResult { get; } = unsignedResult;

	public Money Fee => UnsignedResult.Fee;
	public decimal FeePercentOfSent => UnsignedResult.FeePercentOfSent;
	public Dictionary<HdPubKey, LabelsArray> HdPubKeysWithNewLabels => UnsignedResult.HdPubKeysWithNewLabels;
	public bool SpendsUnconfirmed => UnsignedResult.SpendsUnconfirmed;
	public bool SpendsCoinjoining => UnsignedResult.SpendsCoinjoining;
	public IEnumerable<SmartCoin> InnerWalletOutputs => UnsignedResult.InnerWalletOutputs;
	public IEnumerable<SmartCoin> SpentCoins => UnsignedResult.SpentCoins;
	public IEnumerable<Coin> OuterWalletOutputs => UnsignedResult.OuterWalletOutputs;
}
