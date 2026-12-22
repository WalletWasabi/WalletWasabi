using System.Threading.Tasks;
using WalletWasabi.Fluent.Models;
using WalletWasabi.Fluent.Models.Wallets;
using WalletWasabi.Wallets;

namespace WalletWasabi.Fluent.ViewModels.Dialogs.Authorization;

[NavigationMetaData(Title = "Authorize with Hardware Wallet", NavigationTarget = NavigationTarget.CompactDialogScreen)]
public partial class HardwareWalletAuthDialogViewModel : AuthorizationDialogBase
{
	private readonly IHardwareWalletModel _wallet;
	private readonly TransactionAuthorizationInfo _transactionAuthorizationInfo;

	public HardwareWalletAuthDialogViewModel(UiContext uiContext, IHardwareWalletModel wallet,
		TransactionAuthorizationInfo transactionAuthorizationInfo) : base(uiContext)
	{
		_wallet = wallet;
		_transactionAuthorizationInfo = transactionAuthorizationInfo;
		WalletType = wallet.Settings.WalletType;

		SetupCancel(enableCancel: true, enableCancelOnEscape: true, enableCancelOnPressed: true);

		EnableBack = false;

		AuthorizationFailedMessage = DeviceFailedMessage;
	}

	private static string DeviceFailedMessage => $"Authorization failed.{Environment.NewLine}Please, check your device and try again.";
	private static string LoggedOutMessage => $"Authorization failed.{Environment.NewLine}The wallet is logged out. Please, log in and try again.";

	public WalletType WalletType { get; }

	protected override async Task<bool> AuthorizeAsync()
	{
		// A logged out wallet has no signer, so the device is never contacted: don't blame the device.
		if (!_wallet.IsLoggedIn)
		{
			AuthorizationFailedMessage = LoggedOutMessage;
			return false;
		}

		AuthorizationFailedMessage = DeviceFailedMessage;
		return await _wallet.AuthorizeTransactionAsync(_transactionAuthorizationInfo);
	}
}
