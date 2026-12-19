namespace WalletWasabi.WabiSabi.Models.MultipartyTransaction;

public interface IEvent;

public record RoundCreated(RoundParameters RoundParameters) : IEvent;
public record InputAdded(Coin Coin, OwnershipProof OwnershipProof) : IEvent;
public record OutputAdded(TxOut Output) : IEvent;

public abstract record MultipartyTransactionState
{
	protected MultipartyTransactionState(RoundParameters parameters)
	{
		var builder = ImmutableList.CreateBuilder<IEvent>();
		builder.Add(new RoundCreated(parameters));
		Events = builder.ToImmutable();
	}

	public RoundParameters Parameters => Events.OfType<RoundCreated>().Single().RoundParameters;

	public IEnumerable<Coin> Inputs => Events.OfType<InputAdded>().Select(x => x.Coin);
	public IEnumerable<TxOut> Outputs => Events.OfType<OutputAdded>().Select(x => x.Output);

	public Money Balance => Inputs.Sum(x => x.Amount) - Outputs.Sum(x => x.Value);
	public int EstimatedInputsVsize => Inputs.Sum(x => x.TxOut.ScriptPubKey.EstimateInputVsize());
	public int OutputsVsize => Outputs.Sum(x => x.ScriptPubKey.EstimateOutputVsize());

	public int EstimatedVsize => MultipartyTransactionParameters.SharedOverhead + EstimatedInputsVsize + OutputsVsize;

	public int UnpaidSharedOverhead { get; init; } = MultipartyTransactionParameters.SharedOverhead;

	public FeeRate EffectiveFeeRate => new(Balance, EstimatedVsize - UnpaidSharedOverhead);

	public ImmutableList<IEvent> Events { get; init; } = ImmutableList<IEvent>.Empty;

	public MultipartyTransactionState GetStateFrom(int stateId) =>
		this with
		{
			Events = Events.Skip(stateId).ToImmutableList()
		};

	public MultipartyTransactionState Merge(MultipartyTransactionState diff) =>
		this with
		{
			Events = Events.AddRange(diff.Events)
		};

	public MultipartyTransactionState AddPreviousStates(MultipartyTransactionState origin, uint256 roundId)
	{
		if (origin is not ConstructionState originState)
		{
			return Events.IsEmpty
				? this with { Events = origin.Events }
				: throw new InvalidOperationException(
					"The coordinator is cheating by adding inputs or outputs to an already finalized coinjoin transaction.");
		}

		var replayedState = ReplayEvents(originState, Events, roundId);
		return this with { Events = replayedState.Events };
	}

	public void ValidateEvents(uint256 roundId)
	{
		if (Events.FirstOrDefault() is not RoundCreated roundCreated)
		{
			throw new InvalidOperationException(
				"The coordinator is cheating by reporting a round that does not begin with a round creation event.");
		}

		ReplayEvents(new ConstructionState(roundCreated.RoundParameters), Events.Skip(1).ToImmutableList(), roundId);
	}

	// Replays the events on top of the given state using the same rules the coordinator enforces
	// (AddInput/AddOutput), so a cheating coordinator is detected on the client side.
	private ConstructionState ReplayEvents(ConstructionState state, ImmutableList<IEvent> events, uint256 roundId)
	{
		var commitmentData = new CoinJoinInputCommitmentData(state.Parameters.CoordinationIdentifier, roundId);
		try
		{
			for (var i = 0; i < events.Count; i++)
			{
				// The coordinator adds its own fee output skipping the minimum output amount check and
				// it is always the last event added before the transaction is finalized.
				var canBeCoordinatorFeeOutput = this is SigningState && i == events.Count - 1;
				state = events[i] switch
				{
					InputAdded(var coin, var ownershipProof) => state.AddInput(coin, ownershipProof, commitmentData),
					OutputAdded(var output) when canBeCoordinatorFeeOutput => state.AddOutputNoMinAmountCheck(output),
					OutputAdded(var output) => state.AddOutput(output),
					var unexpectedEvent => throw new InvalidOperationException(
						$"The coordinator is cheating by reporting an unexpected '{unexpectedEvent.GetType().Name}' event.")
				};
			}
		}
		catch (WabiSabiProtocolException e)
		{
			throw new InvalidOperationException(
				$"The coordinator is cheating by breaking the round's rules ({e.ErrorCode}).", e);
		}

		return state;
	}
}
