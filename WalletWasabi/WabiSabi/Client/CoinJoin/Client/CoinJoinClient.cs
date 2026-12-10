using WalletWasabi.Crypto.Randomness;
using WalletWasabi.Helpers;
using WalletWasabi.Exceptions;
using WalletWasabi.WabiSabi.Client.CoinJoin.Manager;
using WalletWasabi.WabiSabi.Client.CoinJoinProgressEvents;
using WalletWasabi.WabiSabi.Client.CredentialDependencies;
using WalletWasabi.WabiSabi.Client.RoundStateAwaiters;
using WalletWasabi.WabiSabi.Client.StatusChangedEvents;
using WalletWasabi.WabiSabi.Coordinator.PostRequests;
using static WalletWasabi.Logging.LoggerTools;

namespace WalletWasabi.WabiSabi.Client.CoinJoin.Client;

public class CoinJoinClient
{
	private static readonly Money MinimumOutputAmountSanity = Money.Coins(0.0001m); // ignore rounds with too big minimum denominations
	private static readonly TimeSpan ExtraPhaseTimeoutMargin = TimeSpan.FromMinutes(2);
	private static readonly TimeSpan ExtraRoundTimeoutMargin = TimeSpan.FromMinutes(10);

	// Maximum delay when spreading the requests in time, except input registration requests which
	// timings only depends on the input-reg timeout and signing requests which timings must be larger.
	// This is a maximum cap the delay can be smaller if the remaining time is less.
	private static readonly TimeSpan MaximumRequestDelay = TimeSpan.FromSeconds(10);

	public CoinJoinClient(
		Func<string, IWabiSabiApiRequestHandler> arenaRequestHandlerFactory,
		IKeyChain keyChain,
		OutputProvider outputProvider,
		RoundStateProvider roundStatusProvider,
		CoinSelector coinSelector,
		CoinJoinConfiguration coinJoinConfiguration,
		InputVerifier verifyInputsExistence,
		LiquidityClueProvider liquidityClueProvider,
		TimeSpan doNotRegisterInLastMinuteTimeLimit = default,
		int minAnonScoreForPayments = 0)
	{
		ArenaRequestHandlerFactory = arenaRequestHandlerFactory;
		_keyChain = keyChain;
		_outputProvider = outputProvider;
		_roundStatusProvider = roundStatusProvider;
		_liquidityClueProvider = liquidityClueProvider;
		_coinJoinConfiguration = coinJoinConfiguration;
		_verifyInputsExistence = verifyInputsExistence;
		_coinSelector = coinSelector;
		_secureRandom = SecureRandom.Instance;
		_doNotRegisterInLastMinuteTimeLimit = doNotRegisterInLastMinuteTimeLimit;
		_minAnonScoreForPayments = minAnonScoreForPayments;
	}

	public event EventHandler<CoinJoinProgressEventArgs>? CoinJoinClientProgress;

	public ImmutableList<SmartCoin> CoinsInCriticalPhase { get; private set; } = [];

	private readonly SecureRandom _secureRandom;
	private Func<string, IWabiSabiApiRequestHandler> ArenaRequestHandlerFactory { get; }
	private readonly IKeyChain _keyChain;
	private readonly OutputProvider _outputProvider;
	private readonly RoundStateProvider _roundStatusProvider;
	private readonly LiquidityClueProvider _liquidityClueProvider;
	private readonly CoinJoinConfiguration _coinJoinConfiguration;
	private readonly InputVerifier _verifyInputsExistence;
	private readonly CoinSelector _coinSelector;
	private readonly TimeSpan _doNotRegisterInLastMinuteTimeLimit;
	private readonly int _minAnonScoreForPayments;
	private readonly TimeSpan _maxWaitingTimeForRound = TimeSpan.FromMinutes(10);

	private async Task<RoundState> WaitForRoundAsync(uint256 excludeRound, CancellationToken token)
	{
		CoinJoinClientProgress.SafeInvoke(this, new WaitingForRound());

		using CancellationTokenSource cts = new(_maxWaitingTimeForRound);
		using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, cts.Token);

		return await _roundStatusProvider
			.CreateRoundAwaiterAsync(
				roundState =>
					roundState.InputRegistrationEnd - DateTimeOffset.UtcNow > _doNotRegisterInLastMinuteTimeLimit
					&& roundState.CoinjoinState.Parameters.AllowedOutputAmounts.Min < MinimumOutputAmountSanity
					&& roundState.Phase == Phase.InputRegistration
					&& !roundState.IsBlame
					&& roundState.Id != excludeRound,
				linkedCts.Token)
			.ConfigureAwait(false);
	}

	private async Task<RoundState> WaitForBlameRoundAsync(uint256 blameRoundId, CancellationToken token)
	{
		var timeout = TimeSpan.FromMinutes(5);
		CoinJoinClientProgress.SafeInvoke(this, new WaitingForBlameRound(DateTimeOffset.UtcNow + timeout));

		using CancellationTokenSource waitForBlameRoundCts = new(timeout);
		using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(waitForBlameRoundCts.Token, token);

		var roundState = await _roundStatusProvider
			.CreateRoundAwaiterAsync(
				roundState => roundState.BlameOf == blameRoundId,
				linkedCts.Token)
			.ConfigureAwait(false);

		if (roundState.Phase is not Phase.InputRegistration)
		{
			throw new InvalidOperationException($"Blame Round ({roundState.Id}): Abandoning: the round is not in Input Registration but in '{roundState.Phase}'.");
		}

		if (roundState.CoinjoinState.Parameters.AllowedOutputAmounts.Min >= MinimumOutputAmountSanity)
		{
			throw new InvalidOperationException($"Blame Round ({roundState.Id}): Abandoning: the minimum output amount is too high.");
		}

		if (roundState.CoinjoinState.Parameters.MinInputCountByRound < _coinJoinConfiguration.AbsoluteMinInputCount)
		{
			throw new InvalidOperationException($"Blame Round ({roundState.Id}): Abandoning: the minimum input count was too low.");
		}

		if (roundState.CoinjoinState.Parameters.MiningFeeRate.SatoshiPerByte > _coinJoinConfiguration.MaxCoinJoinMiningFeeRate)
		{
			var miningFeeRate = roundState.CoinjoinState.Parameters.MiningFeeRate.SatoshiPerByte;
			var maxFeeRate = _coinJoinConfiguration.MaxCoinJoinMiningFeeRate;
			throw new InvalidOperationException($"Blame Round ({roundState.Id}): Abandoning: the mining fee rate for the round was {miningFeeRate} sat/vB but maximum allowed is {maxFeeRate}.");
		}

		return roundState;
	}

	public async Task<CoinJoinResult> StartCoinJoinAsync(Func<IEnumerable<SmartCoin>> coinCandidatesFunc, CancellationToken cancellationToken)
	{
		RoundState? currentRoundState;
		uint256 excludeRound = uint256.Zero;
		ImmutableList<SmartCoin> myCoins;
		SmartCoin[] coinCandidates;

		do
		{
			// Sanity check if we would get coins at all otherwise this will throw.
			coinCandidatesFunc();

			currentRoundState = await WaitForRoundAsync(excludeRound, cancellationToken).ConfigureAwait(false);
			RoundParameters roundParameters = currentRoundState.CoinjoinState.Parameters;

			if (!currentRoundState.IsBlame)
			{
				if (roundParameters.MiningFeeRate.SatoshiPerByte > _coinJoinConfiguration.MaxCoinJoinMiningFeeRate)
				{
					string roundSkippedMessage = $"Mining fee rate was {roundParameters.MiningFeeRate} but max allowed is {_coinJoinConfiguration.MaxCoinJoinMiningFeeRate}.";
					Logger.LogInfo(FormatLog(roundSkippedMessage, currentRoundState));
					throw new CoinJoinClientException(CoinjoinError.MiningFeeRateTooHigh, roundSkippedMessage);
				}
				if (roundParameters.MinInputCountByRound < _coinJoinConfiguration.AbsoluteMinInputCount)
				{
					string roundSkippedMessage = $"Min input count for the round was {roundParameters.MinInputCountByRound} but min allowed is {_coinJoinConfiguration.AbsoluteMinInputCount}.";
					Logger.LogInfo(FormatLog(roundSkippedMessage, currentRoundState));
					throw new CoinJoinClientException(CoinjoinError.MinInputCountTooLow, roundSkippedMessage);
				}
			}

			coinCandidates = coinCandidatesFunc().ToArray();

			var liquidityClue = _liquidityClueProvider.GetLiquidityClue(roundParameters.MaxAmountCredentialValue);
			var utxoSelectionParameters = UtxoSelectionParameters.FromRoundParameters(roundParameters, _outputProvider.DestinationProvider.SupportedScriptTypes);

			myCoins = _coinSelector(coinCandidates, utxoSelectionParameters, liquidityClue);

			if (!roundParameters.AllowedInputTypes.Contains(ScriptType.P2WPKH) || !roundParameters.AllowedOutputTypes.Contains(ScriptType.P2WPKH))
			{
				excludeRound = currentRoundState.Id;
				Logger.LogInfo(FormatLog("Skipping the round since it doesn't support P2WPKH inputs and outputs.", currentRoundState));

				continue;
			}

			if (myCoins.IsEmpty)
			{
				excludeRound = currentRoundState.Id;
				Logger.LogInfo(FormatLog("Skipping the round since none of the wallet's coins is suitable for it.", currentRoundState));

				continue;
			}

			break;
		}
		while (!cancellationToken.IsCancellationRequested);

		if (myCoins.IsEmpty)
		{
			throw new CoinJoinClientException(CoinjoinError.NoCoinsEligibleToMix, $"Stopped looking for a suitable round. No coin was selected from '{coinCandidates.Length}' number of coins, total amount of coins were: {Money.Satoshis(coinCandidates.Sum(c => c.Amount))} BTC.");
		}

		IRoundRestrictions roundRestrictions = UnrestrictedRound.Instance;

		// Keep going to blame round until there's none, so CJs won't be DDoS-ed.
		while (true)
		{
			using CancellationTokenSource coinJoinRoundTimeoutCts = new(
				currentRoundState.InputRegistrationTimeout +
				currentRoundState.CoinjoinState.Parameters.ConnectionConfirmationTimeout +
				currentRoundState.CoinjoinState.Parameters.OutputRegistrationTimeout +
				currentRoundState.CoinjoinState.Parameters.TransactionSigningTimeout +
				ExtraRoundTimeoutMargin);
			using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, coinJoinRoundTimeoutCts.Token);

			var result = await StartRoundAsync(myCoins, roundRestrictions, currentRoundState, linkedCts.Token).ConfigureAwait(false);

			switch (result)
			{
				case DisruptedCoinJoinResult info:
					// Only use successfully registered coins in the blame round.
					myCoins = info.MySignedCoins;
					roundRestrictions = new BlameRoundRestrictions(info.AllRoundCoins);

					Logger.LogInfo(FormatLog("Waiting for the blame round.", currentRoundState));
					currentRoundState = await WaitForBlameRoundAsync(currentRoundState.Id, cancellationToken).ConfigureAwait(false);
					break;

				case SuccessfulCoinJoinResult success:
					return success;

				case FailedCoinJoinResult failure:
					return failure;

				default:
					throw new InvalidOperationException("The coinjoin result type was not handled.");
			}
		}

		throw new InvalidOperationException("Blame rounds were not successful.");
	}

	public async Task<CoinJoinResult> StartRoundAsync(ImmutableList<SmartCoin> mySmartCoins, IRoundRestrictions roundRestrictions, RoundState roundState, CancellationToken cancellationToken)
	{
		var roundId = roundState.Id;

		// the task is watching if the round ends during operations. If it does it will trigger cancellation.
		using CancellationTokenSource waitRoundEndedTaskCts = new();
		using CancellationTokenSource roundEndedCts = new();
		var waitRoundEndedTask = Task.Run(async () =>
		{
			using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(waitRoundEndedTaskCts.Token, cancellationToken);
			var rs = await _roundStatusProvider.CreateRoundAwaiterAsync(roundId, Phase.Ended, linkedCts.Token).ConfigureAwait(false);

			// Indicate that the round was ended. Cancel ongoing operations those are using this CTS.
			roundEndedCts.Cancel();
			return rs;
		});

		try
		{
			ImmutableArray<AliceClient> myAliceClientsThatSigned = [];
			IEnumerable<TxOut> outputTxOuts = [];
			Transaction? unsignedCoinJoin = null;
			try
			{
				using CancellationTokenSource cancelOrRoundEndedCts = CancellationTokenSource.CreateLinkedTokenSource(roundEndedCts.Token, cancellationToken);
				(myAliceClientsThatSigned, outputTxOuts, unsignedCoinJoin) = await ProceedWithRoundAsync(roundState, mySmartCoins, roundRestrictions, cancelOrRoundEndedCts.Token)
						.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// If the Round ended we let the execution continue, otherwise throw.
				if (!roundEndedCts.IsCancellationRequested)
				{
					throw;
				}
			}
			catch (UnexpectedRoundPhaseException ex) when (ex.Actual == Phase.Ended)
			{
				// Do nothing - if the actual state of the round is Ended we let the execution continue.
			}
			catch (WabiSabiProtocolException ex) when (ex.ExceptionData is WrongPhaseExceptionData { CurrentPhase: Phase.Ended })
			{
				// Same as above, the coordinator told us the round ended before our round status did.
			}

			var mySignedCoins = myAliceClientsThatSigned.Select(a => a.SmartCoin).ToImmutableList();

			try
			{
				roundState = await waitRoundEndedTask.ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Logger.LogWarning(FormatLog($"Waiting for the round to end failed with: '{ex}'.", roundState));
				throw new UnknownRoundEndingException(mySignedCoins,
					outputTxOuts.Select(o => o.ScriptPubKey).ToImmutableList(), ex);
			}

			var hash = unsignedCoinJoin is { } tx ? tx.GetHash().ToString() : "Not available";

			var msg = roundState.EndRoundState switch
			{
				EndRoundState.TransactionBroadcasted => $"Broadcast. Coinjoin TxId: ({hash})",
				EndRoundState.TransactionBroadcastFailed => $"Failed to broadcast. Coinjoin TxId: ({hash})",
				EndRoundState.AbortedWithError => "Round abnormally finished.",
				EndRoundState.AbortedNotEnoughAlices => "Aborted. Not enough participants.",
				EndRoundState.AbortedNotEnoughAlicesSigned =>
					"Aborted. Not enough participants signed the coinjoin transaction.",
				EndRoundState.NotAllAlicesSign => "Aborted. Some Alices didn't sign. Go to blame round.",
				EndRoundState.AbortedNotAllAlicesConfirmed => "Aborted. Some Alices didn't confirm.",
				EndRoundState.AbortedLoadBalancing => "Aborted. Load balancing registrations.",
				EndRoundState.None => "Unknown.",
				_ => throw new ArgumentOutOfRangeException(nameof(roundState))
			};

			Logger.LogInfo(FormatLog(msg, roundState));

			// Coinjoin succeeded but wallet had no input in it.
			if (mySignedCoins.IsEmpty && roundState.EndRoundState == EndRoundState.TransactionBroadcasted)
			{
				throw new CoinJoinClientException(CoinjoinError.UserWasntInRound,
					"No inputs participated in this round.");
			}

			if (mySignedCoins.IsEmpty && roundState.EndRoundState == EndRoundState.NotAllAlicesSign)
			{
				Logger.LogInfo(FormatLog("Round ended with NotAllAlicesSign but we have no signed coins. Returning failure.", roundState));
				return new FailedCoinJoinResult();
			}

			return roundState.EndRoundState switch
			{
				EndRoundState.TransactionBroadcasted => new SuccessfulCoinJoinResult(
					Coins: mySignedCoins,
					OutputScripts: outputTxOuts.Select(o => o.ScriptPubKey).ToImmutableList(),
					UnsignedCoinJoin: unsignedCoinJoin!,
					Costs: CalculateCosts(roundState.Assert<SigningState>(), myAliceClientsThatSigned.Select(a => a.SmartCoin.Coin), outputTxOuts)),
				EndRoundState.NotAllAlicesSign => new DisruptedCoinJoinResult(
					mySignedCoins,
					roundState.CoinjoinState.Inputs.ToImmutableArray(),
					roundState.CoinjoinState.Parameters.MiningFeeRate),
				_ => new FailedCoinJoinResult()
			};
		}
		finally
		{
			// Cancel and handle the task.
			waitRoundEndedTaskCts.Cancel();
			try
			{
				await waitRoundEndedTask.ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				// Make sure that to not generate UnobservedTaskException.
				Logger.LogDebug(FormatLog(ex.Message, roundState));
			}

			CoinJoinClientProgress.SafeInvoke(this, new LeavingCriticalPhase());
			CoinJoinClientProgress.SafeInvoke(this, new RoundEnded(roundState));
		}
	}

	private async Task<(ImmutableArray<AliceClient> aliceClientsThatSigned, TxOut[] OutputTxOuts, Transaction UnsignedCoinJoin)> ProceedWithRoundAsync(
		RoundState roundState,
		ImmutableList<SmartCoin> smartCoins,
		IRoundRestrictions roundRestrictions,
		CancellationToken cancellationToken)
	{
		var registeredAliceClients = ImmutableArray<AliceClient>.Empty;
		try
		{
			var roundId = roundState.Id;

			registeredAliceClients = await ProceedWithInputRegAndConfirmAsync(smartCoins, roundState, cancellationToken).ConfigureAwait(false);
			if (!registeredAliceClients.Any())
			{
				var error = smartCoins.Any(coin => coin.IsBanned) ? CoinjoinError.CoinsRejected : CoinjoinError.UserWasntInRound;
				throw new CoinJoinClientException(error, $"None of the {smartCoins.Count} inputs could be registered.");
			}

			Logger.LogInfo(FormatLog($"Successfully registered {registeredAliceClients.Length} inputs.", roundState));

			CoinsInCriticalPhase = registeredAliceClients.Select(alice => alice.SmartCoin).ToImmutableList();

			var (outputTxOuts, verifiedInputs) = await ProceedWithOutputRegistrationPhaseAsync(roundId, registeredAliceClients, roundRestrictions, cancellationToken).ConfigureAwait(false);

			var (unsignedCoinJoin, aliceClientsThatSigned) = await ProceedWithSigningStateAsync(roundId, registeredAliceClients, outputTxOuts, verifiedInputs, cancellationToken).ConfigureAwait(false);

			LogCoinJoinSummary(registeredAliceClients, outputTxOuts, roundState);

			_liquidityClueProvider.UpdateLiquidityClue(roundState.CoinjoinState.Parameters.MaxAmountCredentialValue, unsignedCoinJoin, outputTxOuts);

			return (aliceClientsThatSigned, outputTxOuts, unsignedCoinJoin);
		}
		finally
		{
			foreach (var coins in smartCoins)
			{
				coins.CoinJoinInProgress = false;
			}

			foreach (var aliceClient in registeredAliceClients)
			{
				aliceClient.Finish();
			}
		}
	}

	private async Task<ImmutableArray<AliceClient>> CreateRegisterAndConfirmCoinsAsync(ImmutableList<SmartCoin> smartCoins, RoundState roundState, CancellationToken cancellationToken)
	{
		int eventInvokedAlready = 0;

		UnexpectedRoundPhaseException? lastUnexpectedRoundPhaseException = null;

		var remainingInputRegTime = roundState.InputRegistrationEnd - DateTimeOffset.UtcNow;

		using CancellationTokenSource strictInputRegTimeoutCts = new(remainingInputRegTime);
		using CancellationTokenSource inputRegTimeoutCts = new(remainingInputRegTime + ExtraPhaseTimeoutMargin);
		using CancellationTokenSource connConfTimeoutCts = new(remainingInputRegTime + roundState.CoinjoinState.Parameters.ConnectionConfirmationTimeout + ExtraPhaseTimeoutMargin);
		using CancellationTokenSource registrationsCts = new();
		using CancellationTokenSource confirmationsCts = new();

		using CancellationTokenSource linkedUnregisterCts = CancellationTokenSource.CreateLinkedTokenSource(strictInputRegTimeoutCts.Token, registrationsCts.Token);
		using CancellationTokenSource linkedRegistrationsCts = CancellationTokenSource.CreateLinkedTokenSource(inputRegTimeoutCts.Token, registrationsCts.Token, cancellationToken);
		using CancellationTokenSource linkedConfirmationsCts = CancellationTokenSource.CreateLinkedTokenSource(connConfTimeoutCts.Token, confirmationsCts.Token, cancellationToken);
		using CancellationTokenSource timeoutAndGlobalCts = CancellationTokenSource.CreateLinkedTokenSource(inputRegTimeoutCts.Token, connConfTimeoutCts.Token, cancellationToken);

		async Task<AliceClient?> RegisterInputAsync(SmartCoin coin)
		{
			try
			{
				var aliceArenaClient = new ArenaClient(
					roundState.CreateAmountCredentialClient(_secureRandom),
					roundState.CreateVsizeCredentialClient(_secureRandom),
					_coinJoinConfiguration.CoordinatorIdentifier,
					ArenaRequestHandlerFactory($"alice-{coin.Outpoint}"));

				var aliceClient = await AliceClient.CreateRegisterAndConfirmInputAsync(roundState, aliceArenaClient, coin, _keyChain, _roundStatusProvider, linkedUnregisterCts.Token, linkedRegistrationsCts.Token, linkedConfirmationsCts.Token).ConfigureAwait(false);

				// Right after the first real-cred confirmation happened we entered into critical phase.
				if (Interlocked.Exchange(ref eventInvokedAlready, 1) == 0)
				{
					CoinJoinClientProgress.SafeInvoke(this, new EnteringCriticalPhase());
				}

				return aliceClient;
			}
			catch (WabiSabiProtocolException wpe)
			{
				switch (wpe.ErrorCode)
				{
					case WabiSabiProtocolErrorCode.RoundNotFound:
						// if the round does not exist then it ended/aborted.
						Logger.LogInfo(FormatLog($"{coin.Coin.Outpoint} arrived too late because the round doesn't exist anymore. Aborting input registrations: '{WabiSabiProtocolErrorCode.RoundNotFound}'.", roundState));
						registrationsCts.Cancel();
						confirmationsCts.Cancel();
						break;

					case WabiSabiProtocolErrorCode.WrongPhase:
						if (wpe.ExceptionData is WrongPhaseExceptionData wrongPhaseExceptionData)
						{
							Logger.LogInfo(FormatLog($"{coin.Coin.Outpoint} arrived too late. Aborting input registrations: '{WabiSabiProtocolErrorCode.WrongPhase}'.", roundState));
							if (wrongPhaseExceptionData.CurrentPhase != Phase.InputRegistration)
							{
								// Cancel all remaining pending input registrations because they will arrive late too.
								registrationsCts.Cancel();

								if (wrongPhaseExceptionData.CurrentPhase != Phase.ConnectionConfirmation)
								{
									// Cancel all remaining pending connection confirmations because they will arrive late too.
									confirmationsCts.Cancel();
								}
							}

							if (wrongPhaseExceptionData.CurrentPhase == Phase.Ended)
							{
								throw;
							}
						}
						else
						{
							throw new InvalidOperationException($"Unexpected condition. {nameof(WrongPhaseException)} doesn't contain a {nameof(WrongPhaseExceptionData)} data field.");
						}
						break;

					case WabiSabiProtocolErrorCode.AliceAlreadyRegistered:
						Logger.LogInfo(FormatLog($"{coin.Coin.Outpoint} was already registered.", roundState));
						break;

					case WabiSabiProtocolErrorCode.AliceAlreadyConfirmedConnection:
						Logger.LogInfo(FormatLog($"{coin.Coin.Outpoint} already confirmed connection.", roundState));
						break;

					case WabiSabiProtocolErrorCode.InputSpent:
						// FIXME: Now what?
						Logger.LogWarning(FormatLog($"{coin.Coin.Outpoint} is spent according to the coordinator. The wallet is not fully synchronized, corrupted or the coordinator lies.", roundState));
						break;

					case WabiSabiProtocolErrorCode.InputBanned or WabiSabiProtocolErrorCode.InputLongBanned:
						var inputBannedExData = wpe.ExceptionData as InputBannedExceptionData;
						if (inputBannedExData is null)
						{
							Logger.LogError(FormatLog($"{nameof(InputBannedExceptionData)} is missing.", roundState));
						}
						var bannedUntil = inputBannedExData?.BannedUntil ?? DateTimeOffset.UtcNow + TimeSpan.FromDays(1);

						// Mark the coin now so that we can tell a ban apart from other registration failures.
						coin.BannedUntilUtc = bannedUntil;
						CoinJoinClientProgress.SafeInvoke(this, new CoinBanned(coin, bannedUntil));
						Logger.LogInfo(FormatLog($"{coin.Coin.Outpoint} is banned until {bannedUntil}.", roundState));
						break;

					case WabiSabiProtocolErrorCode.InputNotWhitelisted:
						Logger.LogWarning(FormatLog($"{coin.Coin.Outpoint} cannot be registered in the blame round.", roundState));
						break;

					default:
						Logger.LogInfo(FormatLog($"{coin.Coin.Outpoint} cannot be registered: '{wpe.ErrorCode}'.", roundState));
						break;
				}
			}
			catch (OperationCanceledException ex)
			{
				if (cancellationToken.IsCancellationRequested)
				{
					Logger.LogDebug(FormatLog("User requested cancellation of registration and confirmation.", roundState));
					throw;
				}
				else if (registrationsCts.IsCancellationRequested)
				{
					Logger.LogDebug(FormatLog("Registration was cancelled.", roundState));
				}
				else if (connConfTimeoutCts.IsCancellationRequested)
				{
					Logger.LogDebug(FormatLog("Connection confirmation was cancelled.", roundState));
				}
				else
				{
					Logger.LogDebug(FormatLog(ex.ToString(), roundState));
				}
			}
			catch (UnexpectedRoundPhaseException ex)
			{
				lastUnexpectedRoundPhaseException = ex;
				Logger.LogTrace(FormatLog(ex.ToString(), roundState));
			}
			catch (Exception ex)
			{
				Logger.LogWarning(FormatLog(ex.ToString(), roundState));
			}

			// In case of any exception.
			return null;
		}

		// Gets the list of scheduled dates/time in the remaining available time frame when each alice has to be registered.
		var remainingTimeForRegistration = roundState.InputRegistrationEnd - DateTimeOffset.UtcNow;

		Logger.LogDebug(FormatLog($"Inputs({smartCoins.Count}) registration started - it will end in: {remainingTimeForRegistration:hh\\:mm\\:ss}.", roundState));

		// Decrease the available time, so the clients hurry up.
		var safetyBuffer = TimeSpan.FromMinutes(1);
		var registrationDeadline = roundState.InputRegistrationEnd - safetyBuffer;
		var scheduledDates = GetScheduledDates(smartCoins.Count, DateTimeOffset.UtcNow, registrationDeadline, TimeSpan.MaxValue);

		// Creates scheduled tasks (tasks that wait until the specified date/time and then perform the real registration)
		var aliceClients = smartCoins.Zip(
			scheduledDates,
			async (coin, date) =>
			{
				var delay = date - DateTimeOffset.UtcNow;
				if (delay > TimeSpan.Zero)
				{
					await Task.Delay(delay, timeoutAndGlobalCts.Token).ConfigureAwait(false);
				}
				return await RegisterInputAsync(coin).ConfigureAwait(false);
			})
			.ToImmutableArray();

		await Task.WhenAll(aliceClients).ConfigureAwait(false);

		var successfulAlices = aliceClients
			.Select(x => x.Result)
			.Where(r => r is not null)
			.Cast<AliceClient>()
			.ToImmutableArray();

		if (!successfulAlices.Any() && lastUnexpectedRoundPhaseException is not null)
		{
			throw lastUnexpectedRoundPhaseException;
		}

		return successfulAlices;
	}

	private BobClient CreateBobClient(RoundState roundState)
	{
		var identity = Convert.ToHexString(_secureRandom.GetBytes(20)).ToLower();
		return new BobClient(
			roundState.Id,
			new(
				roundState.CreateAmountCredentialClient(_secureRandom),
				roundState.CreateVsizeCredentialClient(_secureRandom),
				_coinJoinConfiguration.CoordinatorIdentifier,
				ArenaRequestHandlerFactory($"bob-{identity}")));
	}

	internal static CoinjoinCosts CalculateCosts(SigningState signingState, IEnumerable<Coin> myInputs, IEnumerable<TxOut> myOutputs)
	{
		var miningFeeRate = signingState.Parameters.MiningFeeRate;
		var myInputsArray = myInputs.ToArray();

		var myOutputScripts = myOutputs.Select(output => output.ScriptPubKey).ToHashSet();
		var myRegisteredOutputs = signingState.Outputs.Where(output => myOutputScripts.Contains(output.ScriptPubKey)).ToArray();

		var miningFee =
			myInputsArray.Sum(coin => miningFeeRate.GetFee(coin.ScriptPubKey.EstimateInputVsize())) +
			myRegisteredOutputs.Sum(output => miningFeeRate.GetFee(output.ScriptPubKey.EstimateOutputVsize()));

		var wastedDust = myInputsArray.Sum(coin => coin.Amount) - myRegisteredOutputs.Sum(output => output.Value) - miningFee;

		return new CoinjoinCosts(miningFee, wastedDust, Money.Zero);
	}

	internal static bool SanityCheck(IEnumerable<TxOut> expectedOutputs, IEnumerable<TxOut> coinJoinOutputs)
	{
		var consolidatedOutputs = expectedOutputs
			.GroupBy(x => x.ScriptPubKey)
			.Select(g => new TxOut(g.Sum(x => x.Value), g.Key))
			.ToList();

		bool AllExpectedScriptsArePresent() =>
			coinJoinOutputs
				.Select(x => x.ScriptPubKey)
				.IsSuperSetOf(consolidatedOutputs.Select(x => x.ScriptPubKey));

		bool AllOutputsHaveAtLeastTheExpectedValue() =>
			coinJoinOutputs
				.Join(
					consolidatedOutputs,
					x => x.ScriptPubKey,
					x => x.ScriptPubKey,
					(coinjoinOutput, expectedOutput) => coinjoinOutput.Value - expectedOutput.Value)
				.All(x => x >= Money.Zero);

		return AllExpectedScriptsArePresent() && AllOutputsHaveAtLeastTheExpectedValue();
	}

	/// <summary>
	/// Posts the signatures. Success means every Alice signed. A failed request does not take the posted
	/// signatures with it: the failure carries the Alices that did sign, because those inputs are whitelisted
	/// for the blame round. Cancellation propagates as everywhere else.
	/// </summary>
	private async Task<Result<NotAllAlicesSigned>> SignTransactionAsync(
		ImmutableArray<AliceClient> aliceClients,
		PSBT unsignedPsbt,
		DateTimeOffset signingStartTime,
		DateTimeOffset signingEndTime,
		CancellationToken cancellationToken)
	{
		// Maximum signing request delay is 50 seconds, because
		// - the fast track signing phase will be 1m 30s, so we want to give a decent time for the requests to be sent out.
		var maximumSigningRequestDelay = TimeSpan.FromSeconds(50);
		var scheduledDates = GetScheduledDates(aliceClients.Length, signingStartTime, signingEndTime, maximumSigningRequestDelay);

		var tasks = aliceClients.Zip(
			scheduledDates,
			async (aliceClient, scheduledDate) =>
			{
				var delay = scheduledDate - DateTimeOffset.UtcNow;
				if (delay > TimeSpan.Zero)
				{
					await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
				}

				if (aliceClient.SmartCoin.SpenderTransaction is { } spenderTransaction)
				{
					Logger.LogInfo(FormatLog($"Not signing, the coin was spent by {spenderTransaction.GetHash()}.", aliceClient));
					return false;
				}

				try
				{
					await aliceClient.SignTransactionAsync(unsignedPsbt, _keyChain, cancellationToken).ConfigureAwait(false);
					return true;
				}
				catch (WabiSabiProtocolException ex) when (ex.ErrorCode == WabiSabiProtocolErrorCode.WitnessAlreadyProvided)
				{
					Logger.LogDebug(FormatLog("Signature was already sent - bypassing error.", aliceClient));
					return true;
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Logger.LogInfo(FormatLog($"Failed to post the signature: {ex.Message}", aliceClient));
					Logger.LogDebug(FormatLog(ex.ToString(), aliceClient));
					return false;
				}
			})
			.ToImmutableArray();

		var signed = await Task.WhenAll(tasks).ConfigureAwait(false);

		if (signed.All(s => s))
		{
			return Result<NotAllAlicesSigned>.Ok();
		}

		return new NotAllAlicesSigned(aliceClients.Where((_, i) => signed[i]).ToImmutableArray());
	}

	private record NotAllAlicesSigned(ImmutableArray<AliceClient> AliceClientsThatSigned);

	private async Task ReadyToSignAsync(ImmutableArray<AliceClient> aliceClients, DateTimeOffset readyToSignEndTime, CancellationToken cancellationToken)
	{
		var scheduledDates = GetScheduledDates(aliceClients.Length, DateTimeOffset.UtcNow, readyToSignEndTime, MaximumRequestDelay);

		var tasks = aliceClients.Zip(
			scheduledDates,
			async (aliceClient, scheduledDate) =>
			{
				var delay = scheduledDate - DateTimeOffset.UtcNow;
				if (delay > TimeSpan.Zero)
				{
					await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
				}

				try
				{
					await aliceClient.ReadyToSignAsync(cancellationToken).ConfigureAwait(false);
				}
				catch (Exception e)
				{
					// This cannot fail. Otherwise the whole conjoin process will be halted.
					Logger.LogDebug(FormatLog(e.ToString(), aliceClient));
					Logger.LogInfo(FormatLog($"Failed to register signal ready to sign with message {e.Message}. Ignoring...", aliceClient));
				}
			})
			.ToImmutableArray();

		await Task.WhenAll(tasks).ConfigureAwait(false);
	}

	internal virtual ImmutableList<DateTimeOffset> GetScheduledDates(int howMany, DateTimeOffset startTime, DateTimeOffset endTime, TimeSpan maximumRequestDelay)
	{
		var remainingTime = endTime - startTime;
		if (remainingTime > maximumRequestDelay)
		{
			remainingTime = maximumRequestDelay;
		}

		return remainingTime.SamplePoisson(howMany, startTime);
	}

	private void LogCoinJoinSummary(ImmutableArray<AliceClient> registeredAliceClients, IEnumerable<TxOut> myOutputs, RoundState roundState)
	{
		RoundParameters roundParameters = roundState.CoinjoinState.Parameters;
		FeeRate feeRate = roundParameters.MiningFeeRate;

		var totalEffectiveInputAmount = Money.Satoshis(registeredAliceClients.Sum(a => a.EffectiveValue));
		var totalEffectiveOutputAmount = Money.Satoshis(myOutputs.Sum(a => a.Value - feeRate.GetFee(a.ScriptPubKey.EstimateOutputVsize())));
		var effectiveDifference = totalEffectiveInputAmount - totalEffectiveOutputAmount;

		var totalInputAmount = Money.Satoshis(registeredAliceClients.Sum(a => a.SmartCoin.Amount));
		var totalOutputAmount = Money.Satoshis(myOutputs.Sum(a => a.Value));
		var totalDifference = Money.Satoshis(totalInputAmount - totalOutputAmount);

		var inputNetworkFee = Money.Satoshis(registeredAliceClients.Sum(alice => feeRate.GetFee(alice.SmartCoin.Coin.ScriptPubKey.EstimateInputVsize())));
		var outputNetworkFee = Money.Satoshis(myOutputs.Sum(output => feeRate.GetFee(output.ScriptPubKey.EstimateOutputVsize())));
		var totalNetworkFee = inputNetworkFee + outputNetworkFee;

		string[] summary = new string[]
		{
			"",
			$"\tInput total : {totalInputAmount.ToString(true, false)} Eff: {totalEffectiveInputAmount.ToString(true, false)} NetworkFee: {inputNetworkFee.ToString(true, false)}",
			$"\tOutput total: {totalOutputAmount.ToString(true, false)} Eff: {totalEffectiveOutputAmount.ToString(true, false)} NetworkFee: {outputNetworkFee.ToString(true, false)}",
			$"\tTotal diff  : {totalDifference.ToString(true, false)}",
			$"\tEffect diff : {effectiveDifference.ToString(true, false)}",
			$"\tTotal fee   : {totalNetworkFee.ToString(true, false)}"
		};

		Logger.LogDebug(FormatLog(string.Join(Environment.NewLine, summary), roundState));
	}

	private async Task<(TxOut[] OutputTxOuts, ImmutableArray<Coin> VerifiedInputs)> ProceedWithOutputRegistrationPhaseAsync(
		uint256 roundId,
		ImmutableArray<AliceClient> registeredAliceClients,
		IRoundRestrictions roundRestrictions,
		CancellationToken cancellationToken)
	{
		// Waiting for OutputRegistration phase, all the Alices confirmed their connections, so the list of the inputs will be complete.
		var roundState = await _roundStatusProvider.CreateRoundAwaiterAsync(roundId, Phase.OutputRegistration, cancellationToken).ConfigureAwait(false);
		var roundParameters = roundState.CoinjoinState.Parameters;
		var remainingTime = roundParameters.OutputRegistrationTimeout - RoundStateProvider.QueryFrequency;
		var now = DateTimeOffset.UtcNow;
		var outputRegistrationPhaseEndTime = now + remainingTime;

		// Check if the round restrictions for blame rounds are satisfied. If not, it means that the coordinator is trying to cheat.
		if (roundRestrictions is BlameRoundRestrictions restrictions)
		{
			var currentMiningFeeRate = roundState.CoinjoinState.Parameters.MiningFeeRate;

			foreach (var inputCoin in roundState.CoinjoinState.Inputs)
			{
				if (!restrictions.PreviousRoundSignedCoins.Any(c => c.Outpoint == inputCoin.Outpoint))
				{
					// Blame rounds must contain only coins that were in the previous round. If a coin is not whitelisted, it means that the coordinator is trying to cheat.
					Logger.LogWarning(FormatLog($"Coin '{inputCoin.Outpoint}' is not whitelisted for this round. Coordinator is cheating.", roundState));
					throw new CoinJoinClientException(CoinjoinError.CoordinatorMisbehavior, $"Round ({roundState.Id}) contains coin '{inputCoin.Outpoint}' that is not allowed.");
				}
			}
		}

		// Splitting the remaining time.
		// Both operations are done under output registration phase, so we have to do the random timing taking that into account.
		var outputRegistrationEndTime = now + (remainingTime * 0.8); // 80% of the time.
		var readyToSignEndTime = outputRegistrationEndTime + (remainingTime * 0.2); // 20% of the time.

		CoinJoinClientProgress.SafeInvoke(this, new EnteringOutputRegistrationPhase(roundState, outputRegistrationPhaseEndTime));

		using CancellationTokenSource phaseTimeoutCts = new(remainingTime + ExtraPhaseTimeoutMargin);
		using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, phaseTimeoutCts.Token);

		var registeredCoins = registeredAliceClients.Select(x => x.SmartCoin.Coin);
		var availableVsizes = registeredAliceClients.SelectMany(x => x.IssuedVsizeCredentials.Where(y => y.Value > 0)).Select(x => x.Value);

		// Calculate outputs values
		var constructionState = roundState.Assert<ConstructionState>();

		var (ourCoins, theirCoins) = constructionState.Inputs.Partition(x => registeredCoins.Any(y => x.Outpoint == y.Outpoint));
		var registeredCoinEffectiveValues = registeredAliceClients.Select(x => x.EffectiveValue);
		var theirCoinEffectiveValues = theirCoins.Select(x => x.EffectiveValue(roundParameters.MiningFeeRate));

		// Verify that prevout information is correct for our own inputs.
		if (!registeredCoins.All(registeredCoin =>
			    ourCoins.Any(ourCoin =>
				    ourCoin.TxOut.ScriptPubKey.Hash == registeredCoin.TxOut.ScriptPubKey.Hash &&
				    ourCoin.TxOut.Value == registeredCoin.TxOut.Value)))
		{
			throw new CoinJoinClientException(CoinjoinError.CoordinatorLiedAboutInputs, "Coordinator lied about registered inputs. It probably tries to be malicious.");
		}

		// Verify other participants' inputs to detect a malicious coordinator.
		await _verifyInputsExistence(theirCoins.ToArray(), cancellationToken).ConfigureAwait(false);

		// The input set is final from this point on. It is returned so the signing phase can assert
		// that the coordinator did not sneak inputs in after these verifications were performed.
		var verifiedInputs = constructionState.Inputs.ToImmutableArray();

		var arePaymentsAllowed = registeredAliceClients.All(x => x.SmartCoin.IsPrivate(_minAnonScoreForPayments));

		var outputTxOuts = _outputProvider.GetOutputs(roundId, roundParameters, registeredCoins.Select(x => x.Outpoint).ToImmutableArray(), registeredCoinEffectiveValues, theirCoinEffectiveValues, (int)availableVsizes.Sum(), arePaymentsAllowed).ToArray();

		DependencyGraph dependencyGraph = DependencyGraph.ResolveCredentialDependencies(registeredCoinEffectiveValues, outputTxOuts, roundParameters.MiningFeeRate, availableVsizes, roundParameters.MaxAmountCredentialValue, roundParameters.MaxVsizeCredentialValue);
		DependencyGraphTaskScheduler scheduler = new(dependencyGraph);

		var combinedToken = linkedCts.Token;
		try
		{
			// Re-issuances.
			Func<BobClient> bobClientFactory = () => CreateBobClient(roundState);
			Logger.LogInfo(FormatLog("Starting reissuances.", roundState));
			await scheduler.StartReissuancesAsync(registeredAliceClients, bobClientFactory, combinedToken).ConfigureAwait(false);

			// Output registration.
			Logger.LogDebug(FormatLog($"Output registration started - it will end in: {outputRegistrationEndTime - DateTimeOffset.UtcNow:hh\\:mm\\:ss}.", roundState));

			var outputRegistrationScheduledDates = GetScheduledDates(outputTxOuts.Length, DateTimeOffset.UtcNow, outputRegistrationEndTime, MaximumRequestDelay);
			var registrationResult = await scheduler.StartOutputRegistrationsAsync(outputTxOuts, bobClientFactory, outputRegistrationScheduledDates, combinedToken).ConfigureAwait(false);
			registrationResult.MatchDo(
				OnOutputRegistrationSuccess,
				OnOutputRegistrationErrors);
		}
		catch (Exception e)
		{
			Logger.LogInfo(FormatLog($"Failed to register outputs with message '{e.Message}'. Ignoring...", roundState));
			Logger.LogDebug(FormatLog(e.ToString(), roundState));
		}

		// ReadyToSign.
		Logger.LogDebug(FormatLog($"ReadyToSign phase started - it will end in: {readyToSignEndTime - DateTimeOffset.UtcNow:hh\\:mm\\:ss}.", roundState));
		await ReadyToSignAsync(registeredAliceClients, readyToSignEndTime, combinedToken).ConfigureAwait(false);
		Logger.LogDebug(FormatLog($"Alices({registeredAliceClients.Length}) are ready to sign.", roundState));
		return (outputTxOuts, verifiedInputs);

		void OnOutputRegistrationSuccess(Unit _) =>
			Logger.LogInfo(FormatLog($"Outputs({outputTxOuts.Length}) were registered.", roundState));

		void OnOutputRegistrationErrors(DependencyGraphTaskScheduler.OutputRegistrationError[] errors)
		{
			foreach (var e in errors)
			{
				switch (e)
				{
					case DependencyGraphTaskScheduler.UnknownError s:
						Logger.LogInfo(FormatLog($"Script ({s.ScriptPubKey}) registration failed by unknown reasons. Continuing...", roundState));
						break;

					case DependencyGraphTaskScheduler.AlreadyRegisteredScriptError s:
						_outputProvider.DestinationProvider.TrySetScriptStates(KeyState.Used, [s.ScriptPubKey]);
						Logger.LogInfo(FormatLog($"Script ({s.ScriptPubKey}) was already registered. Continuing...", roundState));
						break;
				}
			}
		}
	}

	internal async Task<(Transaction UnsignedCoinJoin, ImmutableArray<AliceClient> AliceClientsThatSigned)> ProceedWithSigningStateAsync(
		uint256 roundId,
		ImmutableArray<AliceClient> registeredAliceClients,
		IEnumerable<TxOut> outputTxOuts,
		ImmutableArray<Coin> verifiedInputs,
		CancellationToken cancellationToken)
	{
		// Signing.
		var roundState = await _roundStatusProvider.CreateRoundAwaiterAsync(roundId, Phase.TransactionSigning, cancellationToken).ConfigureAwait(false);
		var remainingTime = roundState.CoinjoinState.Parameters.TransactionSigningTimeout - TimeSpan.FromSeconds(10); // - _roundStatusProvider.Period; FIXME
		var signingStateEndTime = DateTimeOffset.UtcNow + remainingTime;

		CoinJoinClientProgress.SafeInvoke(this, new EnteringSigningPhase(roundState, signingStateEndTime));

		using CancellationTokenSource phaseTimeoutCts = new(remainingTime + ExtraPhaseTimeoutMargin);
		using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, phaseTimeoutCts.Token);

		Logger.LogDebug(FormatLog($"Transaction signing phase started - it will end in: {signingStateEndTime - DateTimeOffset.UtcNow:hh\\:mm\\:ss}.", roundState));

		var signingState = roundState.Assert<SigningState>();

		// The input set was verified when the output registration phase started. Inputs cannot be added or removed
		// after that point.
		static (OutPoint Outpoint, Script ScriptPubKey, Money Value) InputIdentity(Coin coin) =>
			(coin.Outpoint, coin.TxOut.ScriptPubKey, coin.TxOut.Value);

		var signingInputs = signingState.Inputs.Select(InputIdentity).ToList();
		if (signingInputs.Count != verifiedInputs.Length ||
		    !signingInputs.ToHashSet().SetEquals(verifiedInputs.Select(InputIdentity)))
		{
			throw new CoinJoinClientException(
				CoinjoinError.CoordinatorLiedAboutInputs,
				"The input set of the transaction to sign is not the one verified during the output registration phase. The coordinator is probably malicious.");
		}

		// Only consider our registered inputs that appear in the proposed transaction. This ensures that if we deliberately
		// withhold a valid signature for one of them, the coordinator cannot construct a valid transaction to broadcast.
		var inputsInRound = signingState.Inputs.Select(input => input.Outpoint).ToHashSet();
		var alicesInTransaction = registeredAliceClients
			.Where(alice => inputsInRound.Contains(alice.SmartCoin.Outpoint))
			.ToImmutableArray();
		var unsignedPsbt = signingState.CreateUnsignedPsbt();

		// If everything is okay, then sign all the inputs. Otherwise, in case there are missing outputs, the server is
		// lying (it lied us before when it responded with 200 OK to the OutputRegistration requests or it is lying us
		// now when we identify as satoshi.
		// In this scenario we should ban the coordinator and stop dealing with it.
		// see more: https://github.com/WalletWasabi/WalletWasabi/issues/8171
		var actualInputCount = signingState.Inputs.DistinctBy(i => i.Outpoint).Count();
		var isItSoloCoinjoin = actualInputCount == alicesInTransaction.Length;
		var isItForbiddenSoloCoinjoining = isItSoloCoinjoin && !_coinJoinConfiguration.AllowSoloCoinjoining;
		if (isItForbiddenSoloCoinjoining)
		{
			Logger.LogInfo(FormatLog("I am the only one in that coinjoin.", roundState));
		}

		var hasTooFewInputs = actualInputCount < _coinJoinConfiguration.AbsoluteMinInputCount;
		if (hasTooFewInputs)
		{
			Logger.LogInfo(FormatLog($"Transaction has {actualInputCount} inputs but minimum required is {_coinJoinConfiguration.AbsoluteMinInputCount}.", roundState));
		}

		bool allMyOutputsArePresent = SanityCheck(outputTxOuts, unsignedPsbt.GetGlobalTransaction().Outputs);

		if (!allMyOutputsArePresent)
		{
			Logger.LogInfo(FormatLog("There are missing outputs.", roundState));
		}

		// Assert that the effective fee rate is at least what was agreed on.
		// Otherwise, coordinator could take some of the mining fees for itself.
		// There is a tolerance because before constructing the transaction only an estimation can be computed.
		var isCoordinatorTakingExtraFees = signingState.EffectiveFeeRate.FeePerK.Satoshi <= signingState.Parameters.MiningFeeRate.FeePerK.Satoshi * 0.90;
		if (isCoordinatorTakingExtraFees)
		{
			Logger.LogInfo(FormatLog("Effective fee rate of the transaction is lower than expected.", roundState));
		}

		var allMyInputsArePresent = alicesInTransaction.Length == registeredAliceClients.Length;
		var isCoordinatorMisbehaving = !allMyInputsArePresent || isCoordinatorTakingExtraFees;
		var shouldSign = !isCoordinatorMisbehaving && allMyOutputsArePresent && !isItForbiddenSoloCoinjoining && !hasTooFewInputs;

		var unsignedTx = unsignedPsbt.GetGlobalTransaction();

		if (!shouldSign)
		{
			if (isCoordinatorMisbehaving)
			{
				Logger.LogWarning(FormatLog("Coordinator misbehavior detected, refusing to sign.", roundState));
				CoinJoinClientProgress.SafeInvoke(this, new CoordinatorBanned(_coinJoinConfiguration.CoordinatorUri));
			}
			else
			{
				Logger.LogInfo(FormatLog("Refusing to sign due to coinjoin configuration constraints.", roundState));
			}
			return (unsignedTx, []);
		}

		var combinedToken = linkedCts.Token;
		var delayBeforeSigning = TimeSpan.FromSeconds(roundState.CoinjoinState.Parameters.DelayTransactionSigning ? 50 : 0);
		var signingStateStartTime = DateTimeOffset.UtcNow + delayBeforeSigning;

		CoinJoinClientProgress.SafeInvoke(this, new TransactionSigned(unsignedTx.GetHash(), unsignedTx.Inputs.Select(i => i.PrevOut).ToImmutableArray()));

		var signingResult = await SignTransactionAsync(alicesInTransaction, unsignedPsbt, signingStateStartTime, signingStateEndTime, combinedToken).ConfigureAwait(false);
		var alicesThatSigned = signingResult.Match(_ => alicesInTransaction, failure => failure.AliceClientsThatSigned);
		Logger.LogInfo(FormatLog($"{alicesThatSigned.Length} out of {registeredAliceClients.Length} of your Alices have signed the coinjoin transaction.", roundState));

		return (unsignedTx, alicesThatSigned);
	}

	private async Task<ImmutableArray<AliceClient>> ProceedWithInputRegAndConfirmAsync(ImmutableList<SmartCoin> smartCoins, RoundState roundState, CancellationToken cancellationToken)
	{
		// Because of the nature of the protocol, the input registration and the connection confirmation phases are done subsequently thus they have a merged timeout.
		var timeUntilOutputReg = roundState.InputRegistrationEnd - DateTimeOffset.UtcNow + roundState.CoinjoinState.Parameters.ConnectionConfirmationTimeout;

		using CancellationTokenSource timeUntilOutputRegCts = new(timeUntilOutputReg + ExtraPhaseTimeoutMargin);
		using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeUntilOutputRegCts.Token);

		CoinJoinClientProgress.SafeInvoke(this, new EnteringInputRegistrationPhase(roundState, roundState.InputRegistrationEnd));

		// Register coins.
		var result = await CreateRegisterAndConfirmCoinsAsync(smartCoins, roundState, cancellationToken).ConfigureAwait(false);

		if (!result.IsDefaultOrEmpty)
		{
			// Be aware: at this point we are already in connection confirmation and all the coins got their first confirmation, so this is not exactly the starting time of the phase.
			var estimatedRemainingFromConnectionConfirmation = DateTimeOffset.UtcNow + roundState.CoinjoinState.Parameters.ConnectionConfirmationTimeout;
			CoinJoinClientProgress.SafeInvoke(this, new EnteringConnectionConfirmationPhase(roundState, estimatedRemainingFromConnectionConfirmation));
		}

		return result;
	}

	public interface IRoundRestrictions;
	public record UnrestrictedRound : IRoundRestrictions
	{
		public static readonly UnrestrictedRound Instance = new();
	}

	public record BlameRoundRestrictions(ImmutableArray<Coin> PreviousRoundSignedCoins) : IRoundRestrictions;
}
