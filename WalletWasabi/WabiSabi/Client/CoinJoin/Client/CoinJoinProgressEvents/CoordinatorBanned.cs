namespace WalletWasabi.WabiSabi.Client.CoinJoinProgressEvents;

public class CoordinatorBanned(Uri coordinatorUri) : CoinJoinProgressEventArgs
{
	public Uri CoordinatorUri { get; } = coordinatorUri;
}
