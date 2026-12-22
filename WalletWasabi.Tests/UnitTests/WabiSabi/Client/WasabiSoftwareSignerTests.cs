using NBitcoin;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Tests.Helpers;
using WalletWasabi.WabiSabi.Client;
using WalletWasabi.Wallets;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.WabiSabi.Client;

public class WasabiSoftwareSignerTests
{
	[Fact]
	public async Task SignTransactionTestAsync()
	{
		var keyManager = KeyManager.CreateNew(out _, "", Network.Main);
		var destinationProvider = new InternalDestinationProvider(keyManager);
		var keyChain = new WasabiSoftwareSigner(keyManager,"");

		var coinDestination = destinationProvider.GetNextDestinations(1, false).First();
		var coin = new Coin(BitcoinFactory.CreateOutPoint(), new TxOut(Money.Coins(1.0m), coinDestination));

		var transaction = Transaction.Create(Network.Main);
		transaction.Inputs.Add(coin.Outpoint);
		var psbt = PSBT.FromTransaction(transaction, Network.Main);
		psbt.Inputs[0].WitnessUtxo = coin.TxOut;

		await keyChain.SignAsync(psbt, CancellationToken.None);
		psbt.Finalize();

		var signedTx = psbt.ExtractTransaction();
		Assert.True(signedTx.HasWitness);
	}

	[Fact]
	public async Task SigningErrorFailsTheReturnedTaskAsync()
	{
		var keyManager = KeyManager.CreateNew(out _, "right password", Network.Main);
		var signer = new WasabiSoftwareSigner(keyManager, "wrong password");
		var transaction = Transaction.Create(Network.Main);
		transaction.Inputs.Add(BitcoinFactory.CreateOutPoint());
		var psbt = PSBT.FromTransaction(transaction, Network.Main);

		// The error must be reported through the task, not thrown when the method is called.
		var signing = signer.SignAsync(psbt, CancellationToken.None);

		Assert.True(signing.IsFaulted);
		await Assert.ThrowsAnyAsync<Exception>(() => signing);
	}

	[Fact]
	public async Task CancelledTokenCancelsTheReturnedTaskAsync()
	{
		var keyManager = KeyManager.CreateNew(out _, "", Network.Main);
		var signer = new WasabiSoftwareSigner(keyManager, "");
		var transaction = Transaction.Create(Network.Main);
		transaction.Inputs.Add(BitcoinFactory.CreateOutPoint());
		var psbt = PSBT.FromTransaction(transaction, Network.Main);

		var signing = signer.SignAsync(psbt, new CancellationToken(canceled: true));

		Assert.True(signing.IsCanceled);
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signing);
	}
}
