using WalletWasabi.Blockchain.TransactionBuilding;
using WalletWasabi.Fluent.Models;
using WalletWasabi.Fluent.Models.Wallets;
using WalletWasabi.Fluent.ViewModels.Dialogs.Authorization;

namespace WalletWasabi.Fluent.Helpers;

// TODO: Remove this entire class after SendViewModel is decoupled.
public static class AuthorizationHelpers
{
	public static AuthorizationDialogBase GetAuthorizationDialog(UiContext uiContext, IWalletModel wallet, UnsignedTransactionResult unsignedTransaction)
	{
		var transactionAuthorizationInfo = new TransactionAuthorizationInfo(unsignedTransaction);
		return GetAuthorizationDialog(uiContext, wallet, transactionAuthorizationInfo);
	}

	public static AuthorizationDialogBase GetAuthorizationDialog(UiContext uiContext, IWalletModel wallet, TransactionAuthorizationInfo transactionAuthorizationInfo)
	{
		if (wallet is IHardwareWalletModel hwm)
		{
			return new HardwareWalletAuthDialogViewModel(uiContext, hwm, transactionAuthorizationInfo);
		}
		else
		{
			return new PasswordAuthDialogViewModel(uiContext, wallet, "Send");
		}
	}
}
