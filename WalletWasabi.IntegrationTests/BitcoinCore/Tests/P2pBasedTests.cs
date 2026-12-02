using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.Protocol;
using WalletWasabi.BitcoinP2p;
using WalletWasabi.Blockchain.TransactionBroadcasting;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.IntegrationTests.Infrastructure;
using WalletWasabi.Models;
using WalletWasabi.Services;
using Xunit;

namespace WalletWasabi.IntegrationTests.BitcoinCore.Tests;

public class P2pBasedTests
{
	[Fact]
	public async Task BroadcastsOwnTransactionAndIgnoresOthersAsync()
	{
		var coreNode = await TestNodeBuilder.CreateAsync();
		using var wasabiNode = await coreNode.CreateNewP2pNodeAsync();
		using var observerNode = await coreNode.CreateNewP2pNodeAsync();

		try
		{
			var network = coreNode.Network;
			var rpc = coreNode.RpcClient;
			await rpc.CreateWalletAsync("wallet");
			await rpc.GenerateAsync(blockCount: 101);

			using var key = new Key();
			var address = key.PubKey.GetAddress(ScriptPubKeyType.Segwit, network);
			var fundingTx = await rpc.GetRawTransactionAsync(await rpc.SendToAddressAsync(address, Money.Coins(1)));
			await rpc.GenerateAsync(blockCount: 1);

			var coin = fundingTx.Outputs.AsCoins().Single(x => x.ScriptPubKey == address.ScriptPubKey);
			var ownTx = network.CreateTransactionBuilder()
				.AddCoins(coin)
				.AddKeys(key)
				.SendAll(address)
				.SubtractFees()
				.SendFees(Money.Satoshis(1000))
				.BuildTransaction(sign: true);

			// The event bus is shared with the tests that run in parallel, so remember which transactions were reported.
			var reportedTransactions = new ConcurrentBag<uint256>();
			using var subscription = TestNodeBuilder.EventBus.Subscribe<NewTransactionInMempool>(e => reportedTransactions.Add(e.Transaction.GetHash()));

			// The observer only tells us when the node has announced both transactions to its peers.
			var announced = 0;
			var bothAnnounced = new TaskCompletionSource();
			observerNode.MessageReceived += (_, message) =>
			{
				if (message.Message.Payload is InvPayload inv && Interlocked.Add(ref announced, inv.Inventory.Count(x => x.Type.HasFlag(InventoryType.MSG_TX))) >= 2)
				{
					bothAnnounced.TrySetResult();
				}
			};

			wasabiNode.Behaviors.Add(new P2pBehavior(coreNode.MempoolService));
			using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
			foreach (var node in new[] { wasabiNode, observerNode })
			{
				// The node only announces transactions to a peer after it has processed the peer's verack.
				await node.VersionHandshakeAsync();
				node.PingPong(cts.Token);
			}

			// A transaction of somebody else.
			var foreignTxId = await rpc.SendToAddressAsync(address, Money.Coins(1));

			// Our transaction: we announce it and the node asks for it.
			var entry = coreNode.MempoolService.GetOrAdd(new SmartTransaction(ownTx, Height.Mempool));
			await wasabiNode.SendMessageAsync(new InvPayload(ownTx));
			await entry.BroadcastCompleted.Task.WaitAsync(cts.Token);

			await bothAnnounced.Task.WaitAsync(cts.Token);
			wasabiNode.PingPong(cts.Token);

			var mempool = await rpc.GetRawMempoolAsync(cts.Token);
			Assert.Contains(ownTx.GetHash(), mempool);
			Assert.Contains(foreignTxId, mempool);
			Assert.DoesNotContain(foreignTxId, reportedTransactions);
		}
		finally
		{
			wasabiNode.DisconnectAsync();
			observerNode.DisconnectAsync();
			await coreNode.TryStopAsync();
		}
	}
}
