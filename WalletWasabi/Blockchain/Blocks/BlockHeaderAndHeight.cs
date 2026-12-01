namespace WalletWasabi.Blockchain.Blocks;

/// <summary>
/// Block header along with the block height.
/// </summary>
public record BlockHeaderAndHeight(uint Height, BlockHeader Header)
{
	public ChainedBlock ToChainedBlock() => new(Header, (int)Height);
}
