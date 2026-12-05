using WalletWasabi.Blockchain.TransactionBuilding;

namespace WalletWasabi.Fluent.Models.Wallets;

public record CancellingTransaction(
	RegularTransactionModel TargetTransaction,
	SignedTransactionResult CancelTransaction,
	Amount Fee);
