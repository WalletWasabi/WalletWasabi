namespace WalletWasabi.WabiSabi.Models.MultipartyTransaction;

public record SigningState : MultipartyTransactionState
{
	public SigningState(RoundParameters parameters, IEnumerable<IEvent> events)
		: base(parameters)
	{
		Events = events.ToImmutableList();
	}

	public ImmutableDictionary<int, WitScript> Witnesses { get; init; } = ImmutableDictionary<int, WitScript>.Empty;
	public bool IsFullySigned => UnpublishedWitnesses.Count + Witnesses.Count == SortedInputs.Count;
	private ImmutableDictionary<int, WitScript> UnpublishedWitnesses { get; init; } = ImmutableDictionary<int, WitScript>.Empty;

	public IEnumerable<Coin> UnsignedInputs => SortedInputs.Where((_, i) => !IsInputSigned(i));

	public List<Coin> SortedInputs => Inputs
			.OrderByDescending(x => x.Amount)
			.ThenBy(x => x.Outpoint.ToBytes(), ByteArrayComparer.Comparer)
			.ToList();

	public List<TxOut> SortedOutputs => Outputs
			.GroupBy(x => x.ScriptPubKey)
			.Select(x => new TxOut(x.Sum(y => y.Value), x.Key))
			.OrderByDescending(x => x.Value)
			.ThenBy(x => x.ScriptPubKey.ToBytes(true), ByteArrayComparer.Comparer)
			.ToList();

	public bool IsInputSigned(int index) => Witnesses.ContainsKey(index) || UnpublishedWitnesses.ContainsKey(index);

	public bool IsInputSigned(OutPoint prevout) => IsInputSigned(GetInputIndex(prevout));

	public int GetInputIndex(OutPoint prevout) => SortedInputs.FindIndex(coin => coin.Outpoint == prevout); // this is inefficient but is only used in tests, see also dotnet/runtime#45366

	public SigningState AddWitness(int index, WitScript witness)
	{
		if (IsInputSigned(index))
		{
			throw new WabiSabiProtocolException(WabiSabiProtocolErrorCode.WitnessAlreadyProvided);
		}

		// Verify witness.
		// 1. Find the corresponding registered input.
		Coin registeredCoin = SortedInputs[index];

		// 2. Check the witness is not too long.
		if (VirtualSizeHelpers.VirtualSize(Constants.InputBaseSizeInBytes, witness.ToBytes().Length) > registeredCoin.ScriptPubKey.EstimateInputVsize())
		{
			throw new WabiSabiProtocolException(WabiSabiProtocolErrorCode.SignatureTooLong);
		}

		// 3. Copy UnsignedCoinJoin.
		Transaction cjCopy = CreateUnsignedTransaction();

		// 4. Sign the copy.
		cjCopy.Inputs[index].WitScript = witness;

		// 5. Convert the current input to IndexedTxIn.
		IndexedTxIn currentIndexedInput = cjCopy.Inputs.AsIndexedInputs().Skip(index).First();

		// 6. Verify if currentIndexedInput is correctly signed, if not, return the specific error.
		var precomputedTransactionData = cjCopy.PrecomputeTransactionData(SortedInputs.Select(x => x.TxOut).ToArray());
		if (!currentIndexedInput.VerifyScript(registeredCoin, ScriptVerify.Standard, precomputedTransactionData, out ScriptError error))
		{
			throw new WabiSabiProtocolException(WabiSabiProtocolErrorCode.WrongCoinjoinSignature); // TODO keep script error
		}

		return this with { UnpublishedWitnesses = UnpublishedWitnesses.Add(index, witness) };
	}

	public SigningState PublishWitnesses()
	{
		return this with
		{
			Witnesses = Witnesses.AddRange(UnpublishedWitnesses),
			UnpublishedWitnesses = ImmutableDictionary<int, WitScript>.Empty
		};
	}

	public Transaction CreateUnsignedTransaction()
	{
		var tx = Transaction.Create(Parameters.Network);

		tx.Inputs.AddRange(SortedInputs.Select(x => new TxIn(x.Outpoint)));
		tx.Outputs.AddRange(SortedOutputs);

		return tx;
	}

	public Transaction CreateTransaction()
	{
		var tx = CreateUnsignedTransaction();

		foreach (var (index, witness) in Witnesses.Concat(UnpublishedWitnesses))
		{
			tx.Inputs[index].WitScript = witness;
		}

		return tx;
	}

	/// <summary>Adds the published witnesses to the transaction we signed. The coordinator cannot change the txid this way.</summary>
	public Transaction AddWitnesses(Transaction unsignedCoinJoin)
	{
		foreach (var input in unsignedCoinJoin.Inputs.AsIndexedInputs())
		{
			if (Witnesses.TryGetValue((int)input.Index, out var witness))
			{
				input.WitScript = witness;
			}
		}

		return unsignedCoinJoin;
	}

	public PSBT CreateUnsignedPsbt()
	{
		var tx = CreateUnsignedTransaction();
		var psbt = PSBT.FromTransaction(tx, Parameters.Network, PSBTVersion.PSBTv2);
		psbt.Settings.SigningOptions.TaprootSigHash = TaprootSigHash.All;

		for (var i = 0; i < psbt.Inputs.Count; i++)
		{
			psbt.Inputs[i].WitnessUtxo = SortedInputs[i].TxOut;
		}

		return psbt;
	}
}
