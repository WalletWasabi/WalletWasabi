using NBitcoin;
using WalletWasabi.Serialization;
using WalletWasabi.WabiSabi.Coordinator;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.WabiSabi.Backend;

/// <summary>
/// Tests for the script of the output the coordinator adds to hold the amount the participants could not decompose.
/// </summary>
public class CoordinatorOutputTests
{
	[Fact]
	public void CoordinatorScriptHasTheConfiguredType()
	{
		var segwit = new WabiSabiConfig();
		var taproot = new WabiSabiConfig { CoordinatorScriptType = ScriptPubKeyType.TaprootBIP86 };
		var key = segwit.CoordinatorExtPubKey.Derive(0, false).Derive(1, false).PubKey;

		Assert.Equal(key.GetScriptPubKey(ScriptPubKeyType.Segwit), segwit.DeriveCoordinatorScript(1));
		Assert.Equal(key.GetScriptPubKey(ScriptPubKeyType.TaprootBIP86), taproot.DeriveCoordinatorScript(1));
	}

	[Fact]
	public void CoordinatorScriptTypeIsPersisted()
	{
		var config = new WabiSabiConfig { CoordinatorScriptType = ScriptPubKeyType.TaprootBIP86 };
		var json = JsonEncoder.ToReadableString(config, Encode.WabiSabiConfig);

		var loaded = JsonDecoder.FromString(json, Decode.WabiSabiConfig("WabiSabiConfig.json"))!;
		Assert.Equal(ScriptPubKeyType.TaprootBIP86, loaded.CoordinatorScriptType);
	}

	[Fact]
	public void ConfigsWrittenBeforeTheScriptTypeOptionKeepPayingToSegwit()
	{
		var config = new WabiSabiConfig();
		var json = Encode.WabiSabiConfig(config).AsObject();
		Assert.True(json.Remove("CoordinatorScriptType"));

		var loaded = JsonDecoder.FromString(json.ToJsonString(), Decode.WabiSabiConfig("WabiSabiConfig.json"))!;
		Assert.Equal(ScriptPubKeyType.Segwit, loaded.CoordinatorScriptType);
	}
}
