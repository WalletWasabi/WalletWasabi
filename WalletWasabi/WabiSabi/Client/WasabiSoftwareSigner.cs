using System.Threading;
using System.Threading.Tasks;
using WalletWasabi.Wallets.SilentPayment;

namespace WalletWasabi.WabiSabi.Client;

public class WasabiSoftwareSigner : ISigner
{
	public WasabiSoftwareSigner(KeyManager keyManager, string password)
	{
		if (keyManager.IsWatchOnly)
		{
			throw new ArgumentException("A watch-only key manager cannot be used to initialize a software signer.");
		}

		_keyManager = keyManager;
		_password = password;
	}

	private readonly KeyManager _keyManager;
	private readonly string _password;

	private Key GetMasterKey()
	{
		return _keyManager.GetMasterExtKey(_password).PrivateKey;
	}

	public OwnershipProof GetOwnershipProof(IDestination destination, CoinJoinInputCommitmentData commitmentData)
	{
		Key key = _keyManager.GetSecrets(_password, destination.ScriptPubKey).SingleOrDefault()
			?? throw new InvalidOperationException($"The signing key for '{destination.ScriptPubKey}' was not found.");
		Key masterKey = GetMasterKey();
		BitcoinSecret secret = key.GetBitcoinSecret(_keyManager.GetNetwork(), destination.ScriptPubKey);

		return Extensions.NBitcoinExtensions.GetOwnershipProof(masterKey, secret, destination.ScriptPubKey, commitmentData);
	}

	public Task<PSBT> SignAsync(PSBT psbt, CancellationToken cancellationToken)
	{
		try
		{
			return Task.FromResult(Sign(psbt, cancellationToken));
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return Task.FromCanceled<PSBT>(cancellationToken);
		}
		catch (Exception ex)
		{
			return Task.FromException<PSBT>(ex);
		}
	}

	private PSBT Sign(PSBT psbt, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (psbt.Inputs.Count == 0)
		{
			throw new InvalidOperationException("No inputs to sign.");
		}

		var masterKey = _keyManager.GetMasterExtKey(_password);

		// Resolve silent payment outputs if present (BIP-375)
		if (psbt.HasSilentPaymentOutputs())
		{
			psbt = psbt.ResolveSilentPaymentOutputs(scriptPubKey =>
			{
				if (_keyManager.TryGetKeyForScriptPubKey(scriptPubKey, out var hdPubKey))
				{
					return masterKey.Derive(hdPubKey.FullKeyPath).PrivateKey;
				}
				return null;
			});
		}

		// Sign inputs
		foreach (var input in psbt.Inputs)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (input.GetTxOut() is { } utxo && _keyManager.TryGetKeyForScriptPubKey(utxo.ScriptPubKey, out var hdPubKey))
			{
				var key = masterKey.Derive(hdPubKey.FullKeyPath).PrivateKey;
				input.Sign(key.GetBitcoinSecret(_keyManager.GetNetwork(), utxo.ScriptPubKey).PrivateKey);
			}
		}

		return psbt;
	}
}
