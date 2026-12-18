using System.Threading;
using System.Threading.Tasks;

namespace WalletWasabi.WabiSabi.Client;

public interface ISigner
{
	OwnershipProof GetOwnershipProof(IDestination destination, CoinJoinInputCommitmentData committedData);

	Task<PSBT> SignAsync(PSBT psbt, CancellationToken cancellationToken);
}
