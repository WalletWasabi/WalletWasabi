using WalletWasabi.Tests.Helpers;
using WalletWasabi.WabiSabi.Client;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.Wallets;

/// <summary>
/// Tests for the signer that <see cref="WalletWasabi.Wallets.Wallet.TryLogin(string)"/> gives to each kind of wallet.
/// </summary>
public class WalletSignerTests
{
	[Fact]
	public void SoftwareWalletGetsSoftwareSigner()
	{
		var wallet = new WalletBuilder().WithKeyManager(ServiceFactory.CreateKeyManager("password")).Build();

		Assert.True(wallet.TryLogin("password"));
		Assert.IsType<WasabiSoftwareSigner>(wallet.KeyChain);

		wallet.Logout();
		Assert.Null(wallet.KeyChain);
	}

	[Fact]
	public void HardwareWalletGetsHardwareWalletSigner()
	{
		var wallet = new WalletBuilder().WithKeyManager(ServiceFactory.CreateHardwareWalletKeyManager()).Build();

		Assert.True(wallet.TryLogin(""));
		Assert.IsType<HardwareWalletSigner>(wallet.KeyChain);

		wallet.Logout();
		Assert.Null(wallet.KeyChain);
	}

	[Fact]
	public void WatchOnlyWalletGetsNoSigner()
	{
		var wallet = new WalletBuilder().WithKeyManager(ServiceFactory.CreateWatchOnlyKeyManager()).Build();

		Assert.True(wallet.TryLogin(""));
		Assert.Null(wallet.KeyChain);
	}
}
