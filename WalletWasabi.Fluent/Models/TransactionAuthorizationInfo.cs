using NBitcoin;
using WalletWasabi.Blockchain.TransactionBuilding;

namespace WalletWasabi.Fluent.Models;

public class TransactionAuthorizationInfo(UnsignedTransactionResult unsignedTransactionResult)
{
	public UnsignedTransactionResult UnsignedResult { get; } = unsignedTransactionResult;
	public PSBT Psbt => UnsignedResult.Psbt;
	public SignedTransactionResult? SignedResult { get; set; }
}
