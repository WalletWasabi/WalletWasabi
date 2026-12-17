using System.Threading;
using System.Threading.Tasks;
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

	/// <summary>
	/// Asks the user to authorize the transaction (on the device for hardware wallets, with the passphrase otherwise) and signs it.
	/// </summary>
	/// <returns>The signed transaction, or <c>null</c> if the user did not authorize it.</returns>
	public static async Task<SignedTransactionResult?> AuthorizeAndSignAsync(UiContext uiContext, IWalletModel wallet, UnsignedTransactionResult unsignedTransaction)
	{
		if (wallet is IHardwareWalletModel hardwareWallet)
		{
			var transactionAuthorizationInfo = new TransactionAuthorizationInfo(unsignedTransaction);
			var signedOnDevice = await uiContext.Navigate().To().HardwareWalletAuthDialog(hardwareWallet, transactionAuthorizationInfo).GetResultAsync();
			return signedOnDevice ? transactionAuthorizationInfo.SignedResult : null;
		}

		if (wallet.Auth.HasPassword && !await uiContext.Navigate().To().PasswordAuthDialog(wallet, "Send").GetResultAsync())
		{
			return null;
		}

		return await wallet.Transactions.SignAsync(unsignedTransaction, CancellationToken.None);
	}
}
