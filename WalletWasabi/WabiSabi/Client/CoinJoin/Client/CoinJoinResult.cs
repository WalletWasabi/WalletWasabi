namespace WalletWasabi.WabiSabi.Client.CoinJoin.Client;

public abstract record CoinJoinResult;

public record SuccessfulCoinJoinResult(
	ImmutableList<SmartCoin> Coins,
	ImmutableList<Script> OutputScripts,
	Transaction UnsignedCoinJoin,
	Transaction? SignedCoinJoin,
	CoinjoinCosts Costs) : CoinJoinResult;

public record FailedCoinJoinResult : CoinJoinResult;

public record DisruptedCoinJoinResult(
	ImmutableList<SmartCoin> MySignedCoins,
	ImmutableArray<Coin> AllRoundCoins,
	FeeRate MiningFeeRate) : CoinJoinResult;
