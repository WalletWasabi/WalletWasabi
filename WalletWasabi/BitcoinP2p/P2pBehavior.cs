using NBitcoin;
using NBitcoin.Protocol;
using NBitcoin.Protocol.Behaviors;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using WalletWasabi.Blockchain.Mempool;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Extensions;
using WalletWasabi.Logging;

namespace WalletWasabi.BitcoinP2p;

public class P2pBehavior : NodeBehavior
{
	private const int MaxInvSize = 50000;

	private static readonly ConcurrentDictionary<Node, FeeRate> PeerFeeFilters = new();

	public P2pBehavior(MempoolService mempoolService)
	{
		MempoolService = mempoolService;
	}

	public MempoolService MempoolService { get; }

	public static FeeRate? GetMinPeerFeeFilter() =>
		PeerFeeFilters.Select(x => x.Value).MinOrDefault();

	public static Node[] GetNodesWillingToRelay(FeeRate feeRate) =>
		PeerFeeFilters
			.Where(x => x.Key.IsConnected)
			.Where(x => x.Value <= feeRate)
			.Select(x => x.Key)
			.ToArray();

	protected override void AttachCore()
	{
		AttachedNode.MessageReceived += AttachedNode_MessageReceivedAsync;
		PeerFeeFilters[AttachedNode] = new FeeRate(1m);
	}

	protected override void DetachCore()
	{
		AttachedNode.MessageReceived -= AttachedNode_MessageReceivedAsync;
		PeerFeeFilters.TryRemove(AttachedNode, out _);
	}

	private async void AttachedNode_MessageReceivedAsync(Node node, IncomingMessage message)
	{
		try
		{
			if (message.Message.Payload is GetDataPayload getDataPayload)
			{
				await ProcessGetDataAsync(node, getDataPayload).ConfigureAwait(false);
			}
			else if (message.Message.Payload is FeeFilterPayload feeFilterPayload)
			{
				PeerFeeFilters[node] = feeFilterPayload.FeeRate;
			}
			else if (message.Message.Payload is InvPayload invPayload)
			{
				ProcessInventory(node, invPayload);
			}
		}
		catch (OperationCanceledException ex)
		{
			Logger.LogDebug(ex);
		}
		catch (Exception ex)
		{
			Logger.LogInfo($"Ignoring {ex.GetType()}: {ex.Message}");
			Logger.LogDebug(ex);
		}
	}

	private void ProcessInventory(Node node, InvPayload invPayload)
	{
		// We never ask peers for transactions. An announcement only tells us that one of ours propagated.
		foreach (var inv in invPayload.Inventory.Where(inv => inv.Type.HasFlag(InventoryType.MSG_TX)))
		{
			if (MempoolService.TryGetFromBroadcastStore(inv.Hash, out TransactionBroadcastEntry? entry))
			{
				entry.ConfirmPropagationOnce(node.RemoteSocketEndpoint);
			}
		}
	}

	private async Task ProcessGetDataAsync(Node node, GetDataPayload payload)
	{
		if (payload.Inventory.Count > MaxInvSize)
		{
			Logger.LogDebug($"Received inventory too big. {nameof(MaxInvSize)}: {MaxInvSize}, Node: {node.RemoteSocketEndpoint}");
			return;
		}

		foreach (var inv in payload.Inventory.Where(inv => inv.Type.HasFlag(InventoryType.MSG_TX) || inv.Type.HasFlag(InventoryType.MSG_WTX)))
		{
			if (MempoolService.TryGetFromBroadcastStore(inv.Hash, out TransactionBroadcastEntry? entry)) // If we have the transaction to be broadcasted then broadcast it now.
			{
				if (!node.IsConnected)
				{
					Logger.LogDebug($"Could not serve transaction. Node ({node.RemoteSocketEndpoint}) is not connected anymore: {entry.TransactionId}.");
				}
				else
				{
					var txPayload = new TxPayload(entry.Transaction.Transaction);
					await node.SendMessageAsync(txPayload).ConfigureAwait(false);
					entry.BroadcastedTo(node.RemoteSocketEndpoint, node.Network);
					Logger.LogDebug($"Successfully served transaction to node ({node.RemoteSocketEndpoint}): {entry.TransactionId}.");
				}
			}
		}
	}

	public override object Clone() => new P2pBehavior(MempoolService);
}
