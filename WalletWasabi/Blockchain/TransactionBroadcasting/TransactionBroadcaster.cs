using NBitcoin.Protocol;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using NBitcoin.RPC;
using WalletWasabi.BitcoinRpc;
using WalletWasabi.Blockchain.Mempool;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Models;
using WalletWasabi.WebClients.Wasabi;
using System.Text;
using WalletWasabi.BitcoinP2p;
using WalletWasabi.WebClients;
using System.Net.Mime;
using WalletWasabi.Services.NodesManagement;

namespace WalletWasabi.Blockchain.TransactionBroadcasting;

using BroadcastingResult = Result<BroadcastOk, BroadcastError>;


public abstract record BroadcastOk
{
	public record BroadcastByRpc : BroadcastOk;

	public record BroadcastByNetwork(EndPoint[] Nodes) : BroadcastOk;

	public record BroadcastByExternalParty(string ExternalApiName) : BroadcastOk;
}

public abstract record BroadcastError
{
	public record SpentError : BroadcastError;
	public record RpcError(string RpcErrorMessage) : BroadcastError;
	public record Unknown(string Message) : BroadcastError;
	public record NotEnoughP2pNodes : BroadcastError;
	public record AggregatedErrors(BroadcastError[] Errors) : BroadcastError;
	public record Timeout(string Message) : BroadcastError;
	public record FeeTooLowForPeers(FeeRate TxFeeRate, FeeRate MinPeerFeeRate, SmartTransaction Transaction) : BroadcastError;
}

public interface IBroadcaster
{
	Task<BroadcastingResult> BroadcastAsync(SmartTransaction tx, CancellationToken cancellationToken);
}

public class RpcBroadcaster(IRPCClient rpcClient) : IBroadcaster
{
	public async Task<BroadcastingResult> BroadcastAsync(SmartTransaction tx, CancellationToken cancellationToken)
	{
		Logger.LogInfo($"Trying to broadcast transaction via RPC:{tx.GetHash()}.");
		try
		{
			await rpcClient.SendRawTransactionAsync(tx.Transaction, cancellationToken).ConfigureAwait(false);
			return BroadcastingResult.Ok(new BroadcastOk.BroadcastByRpc());
		}
		catch (RPCException ex)
		{
			// RPCCodeMessage only describes the error code; the node's reason is in Message.
			return BroadcastingResult.Fail(new BroadcastError.RpcError($"{ex.RPCCodeMessage} ({ex.Message})"));
		}
		catch (SocketException se) when (se.SocketErrorCode == SocketError.ConnectionRefused)
		{
			return BroadcastingResult.Fail(
				new BroadcastError.RpcError("Failed to connect to Bitcoin RPC. Connection refused."));
		}
		catch (Exception ex)
		{
			return BroadcastingResult.Fail(new BroadcastError.Unknown(ex.Message));
		}
	}
}

public class ExternalTransactionBroadcaster : IBroadcaster
{
	public static readonly ImmutableArray<ExternalBroadcasterInfo> Providers =
	[
		new("BlockstreamInfo", ("https://blockstream.info/", "http://explorerzydxu5ecjrkwceayqybizmpjjznk5izmitf2modhcusuqlid.onion/"), "api/tx"),
		new("MempoolSpace", ("https://mempool.space/", "http://mempoolhqx4isw62xs7abwphsq7ldayuidyx2v2oethdhhj6mlo2r6ad.onion/"), "api/tx")
	];

	public static readonly ImmutableArray<ExternalBroadcasterInfo> TestNet4Providers =
	[
		new("MempoolSpace", ("https://mempool.space/testnet4/", "http://mempoolhqx4isw62xs7abwphsq7ldayuidyx2v2oethdhhj6mlo2r6ad.onion/testnet4/"), "api/tx")
	];

	public static readonly ImmutableArray<ExternalBroadcasterInfo> SignetProviders =
	[
		new("MempoolSpace", ("https://mempool.space/signet/", "http://mempoolhqx4isw62xs7abwphsq7ldayuidyx2v2oethdhhj6mlo2r6ad.onion/signet/"), "api/tx")
	];

	/// <summary>Gets the sorted list of external transaction broadcasters with the preferred provider first.</summary>
	public static ExternalBroadcasterInfo[] GetSortedBroadcasters(string mainProviderName, Network network)
	{
		var providers = network switch
		{
			var n when n == Network.Main => Providers,
			var n when n == Network.TestNet => TestNet4Providers,
			var n when n == Bitcoin.Instance.Signet => SignetProviders,
			_ => throw new NotSupportedException($"Network '{network}' is not supported."),
		};

		if (!providers.Any(x => x.Name.Equals(mainProviderName, StringComparison.InvariantCultureIgnoreCase)))
		{
			throw new NotSupportedException($"Transaction broadcaster '{mainProviderName}' is not supported");
		}

		// The main provider will be the first one in the list, so it will be tried first.
		return providers
			.OrderBy(p => p.Name.Equals(mainProviderName, StringComparison.InvariantCultureIgnoreCase) ? 0 : 1)
			.ToArray();
	}

	public ExternalTransactionBroadcaster(ExternalBroadcasterInfo broadcaster, IHttpClientFactory httpClientFactory)
	{
		Broadcaster = broadcaster;
		HttpClientFactory = httpClientFactory;
		_userAgentGetter = UserAgent.GenerateUserAgentPicker();
	}

	public IHttpClientFactory HttpClientFactory { get; }

	private UserAgentPicker _userAgentGetter;

	private ExternalBroadcasterInfo Broadcaster { get; init; }

	public async Task<BroadcastingResult> BroadcastAsync(SmartTransaction tx, CancellationToken cancellationToken)
	{
		Logger.LogInfo($"Trying to broadcast transaction via '{Broadcaster.Name}' API. TxID: {tx.GetHash()}.");
		try
		{
			Uri requestUri = HttpClientFactory is OnionHttpClientFactory ? new Uri(Broadcaster.ApiDomain.Onion) : new Uri(Broadcaster.ApiDomain.ClearNet);

			using var httpClient = HttpClientFactory.CreateClient($"{Broadcaster.Name}-{tx.GetHash()}");
			httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", _userAgentGetter());
			using var content = new StringContent($"{tx.Transaction.ToHex()}", Encoding.UTF8, MediaTypeNames.Application.Json);

			using var response = await httpClient.PostAsync(new Uri(requestUri, Broadcaster.ApiEndpoint), content, cancellationToken).ConfigureAwait(false);
			response.EnsureSuccessStatusCode($"Error broadcasting tx {tx.GetHash()} to {Broadcaster.Name}");

			return BroadcastingResult.Ok(new BroadcastOk.BroadcastByExternalParty(Broadcaster.Name));
		}
		catch (HttpRequestException ex)
		{
			return RpcErrorTools.IsSpentError(ex.Message)
				? BroadcastingResult.Fail(new BroadcastError.SpentError())
				: BroadcastingResult.Fail(new BroadcastError.Unknown(ex.Message));
		}
		catch (Exception ex)
		{
			return BroadcastingResult.Fail(new BroadcastError.Unknown(ex.Message));
		}
	}

	public record ExternalBroadcasterInfo(string Name, (string ClearNet, string Onion) ApiDomain, string ApiEndpoint);
}

public class NetworkBroadcaster(MempoolService mempoolService, P2pNodeListProvider p2pNodeListProvider, int minBroadcastNodes) : IBroadcaster
{
	public async Task<BroadcastingResult> BroadcastAsync(SmartTransaction tx, CancellationToken cancellationToken)
	{
		var connectedNodes = p2pNodeListProvider();
		if (connectedNodes.Length <  minBroadcastNodes)
		{
			return BroadcastingResult.Fail(new BroadcastError.NotEnoughP2pNodes());
		}

		var nodesWillingToRelayTx = connectedNodes;
		if (tx.TryGetFeeRate(out var txFeeRate))
		{
			nodesWillingToRelayTx = P2pBehavior.GetNodesWillingToRelay(txFeeRate).Intersect(connectedNodes).ToImmutableArray();
			if (nodesWillingToRelayTx.Length < minBroadcastNodes)
			{
				if (P2pBehavior.GetMinPeerFeeFilter() is { } minPeerFeeRate)
				{
					return BroadcastingResult.Fail(new BroadcastError.FeeTooLowForPeers(txFeeRate, minPeerFeeRate, tx));
				}
				return BroadcastingResult.Fail(new BroadcastError.NotEnoughP2pNodes());
			}
		}

		var broadcastToNode = nodesWillingToRelayTx
			.Where(n => n.IsConnected)
			.OrderBy(_ => Guid.NewGuid())
			.Take(Math.Max(minBroadcastNodes, 1 + connectedNodes.Length / 5))
			.ToArray();

		var broadcastToNodeTasks = broadcastToNode
			.Select(n => BroadcastCoreAsync(tx, n, cancellationToken))
			.ToList();

		var tasksToWaitFor = broadcastToNodeTasks.ToList();
		Task<BroadcastingResult> completedTask;
		do
		{
			completedTask = await Task.WhenAny(tasksToWaitFor).ConfigureAwait(false);
			tasksToWaitFor.Remove(completedTask);
			var result = await completedTask.ConfigureAwait(false);
			if (result.IsOk)
			{

				var confirmation = await ConfirmPropagationAsync(tx, cancellationToken).ConfigureAwait(false);
				foreach (var node in broadcastToNode)
				{
					node.DisconnectAsync();
				}

				return confirmation;
			}
		} while (completedTask.IsFaulted && tasksToWaitFor.Count > 0);

		var results = await Task.WhenAll(broadcastToNodeTasks).ConfigureAwait(false);
		var errors = results
			.Select(r => r.Match(_ => (IsError: false, Error: null)!, e => (IsError: true, Error: e)))
			.Where(x => x.IsError)
			.Select(x => x.Error)
			.ToArray();
		return BroadcastingResult.Fail(new BroadcastError.AggregatedErrors(errors));
	}

	private async Task<BroadcastingResult> BroadcastCoreAsync(SmartTransaction tx, Node node, CancellationToken cancellationToken)
	{
		Logger.LogInfo($"Trying to broadcast transaction with random node ({node.RemoteSocketAddress}):{tx.GetHash()}.");
		var entry = mempoolService.GetOrAdd(tx);
		var invPayload = new InvPayload(tx.Transaction);

		await node.SendMessageAsync(invPayload).WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);

		var broadcastTimeoutTask = Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
		var broadcastTask = entry.BroadcastCompleted.Task;
		var broadcastFinishedTask = await Task.WhenAny([broadcastTimeoutTask, broadcastTask]).ConfigureAwait(false);

		if (broadcastFinishedTask == broadcastTimeoutTask)
		{
			return BroadcastingResult.Fail(new BroadcastError.Unknown($"Timed out to broadcast to {node.RemoteSocketEndpoint} node"));
		}

		var broadcasters = await broadcastTask.ConfigureAwait(false);
		return BroadcastingResult.Ok(new BroadcastOk.BroadcastByNetwork(broadcasters));
	}

	private	async Task<BroadcastingResult> ConfirmPropagationAsync(SmartTransaction tx, CancellationToken cancellationToken)
	{
		var entry = mempoolService.GetOrAdd(tx);
		var propagationTimeoutTask = Task.Delay(TimeSpan.FromSeconds(21), cancellationToken);
		var propagationTask = entry.PropagationConfirmed.Task;
		var propagationFinishedTask = await Task.WhenAny([propagationTimeoutTask, propagationTask]).ConfigureAwait(false);

		if (propagationFinishedTask == propagationTimeoutTask)
		{
			return BroadcastingResult.Fail(new BroadcastError.Timeout("Timed out to verify propagation"));
		}

		var propagators = await propagationTask.ConfigureAwait(false);
		return BroadcastingResult.Ok(new BroadcastOk.BroadcastByNetwork(propagators));
	}
}

public class TransactionBroadcaster(IBroadcaster[] broadcasters, MempoolService mempoolService)
{
	public async Task SendTransactionAsync(SmartTransaction tx, CancellationToken cancellationToken = default)
	{
		var rpcErrors = new List<string>();
		foreach (var broadcaster in broadcasters)
		{
			BroadcastingResult result = await broadcaster.BroadcastAsync(tx, cancellationToken).ConfigureAwait(false);
			if (result.IsOk)
			{
				ReportSuccessfulBroadcast(result.Value, tx.GetHash());
				BelieveTransaction(tx);
				return;
			}

			ReportError(result.Error);
			if (result.Error is BroadcastError.RpcError rpcError)
			{
				rpcErrors.Add(rpcError.RpcErrorMessage);
			}
		}

		// Name the node's reason, so the caller sees why the transaction was rejected.
		throw new InvalidOperationException(rpcErrors.Count == 0
			? "Error while sending transaction."
			: $"Error while sending transaction: {string.Join("; ", rpcErrors)}");
	}

	private void ReportError(BroadcastError broadcastError)
	{
		switch (broadcastError)
		{
			case BroadcastError.RpcError rpcError:
				Logger.LogInfo($"Failed to broadcast transaction via RPC. Reason: {rpcError.RpcErrorMessage}.");
				break;
			case BroadcastError.Timeout _:
				Logger.LogWarning("The transaction might have been broadcast but the propagation was not confirmed in time.");
				break;
			case BroadcastError.SpentError _:
				Logger.LogError("Failed to broadcast transaction. There are spent inputs.");
				break;
			case BroadcastError.NotEnoughP2pNodes _:
				Logger.LogInfo("Failed to broadcast transaction via peer-to-peer network: We are not connected to enough nodes.");
				break;
			case BroadcastError.FeeTooLowForPeers feeTooLow:
				Logger.LogInfo($"Failed to broadcast transaction via peer-to-peer network: {feeTooLow.TxFeeRate} is below the minimum required {feeTooLow.MinPeerFeeRate}.");
				break;
			case BroadcastError.Unknown unknown:
				Logger.LogInfo($"Failed to broadcast transaction: {unknown.Message}.");
				break;
			case BroadcastError.AggregatedErrors aggregatedErrors:
				foreach (var error in aggregatedErrors.Errors)
				{
					ReportError(error);
				}
				break;
			default:
				throw new ArgumentOutOfRangeException(nameof(broadcastError));
		}
	}

	private	void ReportSuccessfulBroadcast(BroadcastOk ok, uint256 txId)
	{
		switch (ok)
		{
			case BroadcastOk.BroadcastByRpc:
				Logger.LogInfo($"Transaction is successfully broadcast {txId} by local node RPC interface.");
				break;
			case BroadcastOk.BroadcastByNetwork n:
				foreach (var propagator in n.Nodes)
				{
					Logger.LogInfo($"Transaction is successfully propagated {txId} confirmed by {propagator}.");
				}
				break;
			case BroadcastOk.BroadcastByExternalParty apiName:
				Logger.LogInfo($"Transaction is successfully broadcast {txId} by {apiName.ExternalApiName}.");
				break;
		}
	}

	private void BelieveTransaction(SmartTransaction transaction)
	{
		if (transaction.Height == Height.Unknown)
		{
			transaction.SetUnconfirmed();
		}

		mempoolService.TryAddToBroadcastStore(transaction);
		mempoolService.ReportSuccessfullyBroadcastedTransaction(transaction);
	}
}

public static class MempoolServiceExtensions
{
	public static TransactionBroadcastEntry GetOrAdd(this MempoolService mempoolService, SmartTransaction tx)
	{
		var txId = tx.GetHash();
		if (!mempoolService.TryAddToBroadcastStore(tx)) // So we'll reply to INV with this transaction.
		{
			Logger.LogDebug($"Transaction {txId} was already present in the broadcast store.");
		}
		if (!mempoolService.TryGetFromBroadcastStore(txId, out TransactionBroadcastEntry? entry))
		{
			throw new InvalidOperationException($"Transaction {txId} was not found in the broadcast store.");
		}

		return entry;
	}
}

public static class NetworkExtensions
{
	extension(Network network)
	{
		public int MinBroadcastNodes => network == Network.RegTest ? 1 : 2;
	}
}
