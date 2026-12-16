namespace WalletWasabi.WabiSabi.Client;

public interface ISigner
{
	OwnershipProof GetOwnershipProof(IDestination destination, CoinJoinInputCommitmentData committedData);

	PSBT Sign(PSBT psbt);
}
