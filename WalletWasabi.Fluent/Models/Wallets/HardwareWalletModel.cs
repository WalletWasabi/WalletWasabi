using System.Threading.Tasks;
using System.Threading;
using WalletWasabi.Wallets;
using WalletWasabi.Logging;
using WalletWasabi.WabiSabi.Client;

namespace WalletWasabi.Fluent.Models.Wallets;

internal class HardwareWalletModel : WalletModel, IHardwareWalletModel
{
	public HardwareWalletModel(IServices services, Wallet wallet, AmountProvider amountProvider) : base(services, wallet, amountProvider)
	{
		if (!wallet.KeyManager.IsHardwareWallet)
		{
			throw new InvalidOperationException($"Wallet '{wallet.WalletName}' is not a hardware wallet. Cannot initialize instance of type HardwareWalletModel.");
		}

		_signer = new HardwareWalletSigner(wallet.Network, wallet.KeyManager.MasterFingerprint.Value);
	}

	private readonly ISigner _signer;

	public async Task<bool> AuthorizeTransactionAsync(TransactionAuthorizationInfo transactionAuthorizationInfo)
	{
		try
		{
			transactionAuthorizationInfo.SignedResult = await transactionAuthorizationInfo.UnsignedResult.SignAsync(_signer, CancellationToken.None);
			return true;
		}
		catch (Exception ex)
		{
			Logger.LogError(ex);
			return false;
		}
	}
}
