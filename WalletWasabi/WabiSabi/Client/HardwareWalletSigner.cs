using System.Threading;
using System.Threading.Tasks;
using WalletWasabi.Hwi;

namespace WalletWasabi.WabiSabi.Client;

/// <summary>
/// Signs PSBTs by delegating to the hardware wallet identified by its master fingerprint through HWI.
/// </summary>
public class HardwareWalletSigner : ISigner
{
	private static readonly TimeSpan BaseTimeout = TimeSpan.FromMinutes(3);
	private static readonly TimeSpan AdditionalTimeoutPer10Inputs = TimeSpan.FromMinutes(1);

	public HardwareWalletSigner(Network network, HDFingerprint masterFingerprint)
	{
		_network = network;
		_masterFingerprint = masterFingerprint;
	}

	private readonly Network _network;
	private readonly HDFingerprint _masterFingerprint;

	public OwnershipProof GetOwnershipProof(IDestination destination, CoinJoinInputCommitmentData committedData)
	{
		throw new NotSupportedException("Hardware wallets cannot generate ownership proofs.");
	}

	public async Task<PSBT> SignAsync(PSBT psbt, CancellationToken cancellationToken)
	{
		if (psbt.Inputs.Count == 0)
		{
			throw new InvalidOperationException("No inputs to sign.");
		}

		// The user has to confirm every input on the device, so give more time to transactions with many inputs.
		var timeout = BaseTimeout + (psbt.Inputs.Count / 10 * AdditionalTimeoutPer10Inputs);
		using var timeoutCts = new CancellationTokenSource(timeout);
		using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);

		var client = new HwiClient(_network);
		return await client.SignTxAsync(_masterFingerprint, psbt, linkedCts.Token).ConfigureAwait(false);
	}
}
