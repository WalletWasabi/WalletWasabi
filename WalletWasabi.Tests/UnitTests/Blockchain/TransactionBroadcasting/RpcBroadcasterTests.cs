using NBitcoin.RPC;
using System.Threading;
using System.Threading.Tasks;
using WalletWasabi.Blockchain.Mempool;
using WalletWasabi.Blockchain.TransactionBroadcasting;
using WalletWasabi.Services;
using WalletWasabi.Tests.Helpers;
using WalletWasabi.Tests.UnitTests.Mocks;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.Blockchain.TransactionBroadcasting;

public class RpcBroadcasterTests
{
	private const string NodeReason = "insufficient fee, rejecting replacement";

	private static MockRpcClient RejectingRpcClient() => new()
	{
		OnSendRawTransactionAsync = _ => throw new RPCException(RPCErrorCode.RPC_VERIFY_REJECTED, NodeReason, null)
	};

	[Fact]
	public async Task BroadcastAsync_Rejected_KeepsTheNodeReason()
	{
		var tx = BitcoinFactory.CreateSmartTransaction();
		var broadcaster = new RpcBroadcaster(RejectingRpcClient());

		var result = await broadcaster.BroadcastAsync(tx, CancellationToken.None);

		Assert.False(result.IsOk);
		var error = Assert.IsType<BroadcastError.RpcError>(result.Error);
		Assert.Contains(NodeReason, error.RpcErrorMessage);
	}

	[Fact]
	public async Task SendTransactionAsync_AllBroadcastersFail_NamesTheNodeReason()
	{
		var tx = BitcoinFactory.CreateSmartTransaction();
		var broadcaster = new TransactionBroadcaster([new RpcBroadcaster(RejectingRpcClient())], new MempoolService(new EventBus()));

		var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => broadcaster.SendTransactionAsync(tx, CancellationToken.None));

		Assert.Contains(NodeReason, ex.Message);
	}
}
