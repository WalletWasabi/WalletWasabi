using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.JsonConverters;
using Newtonsoft.Json;
using NScheme;
using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Blockchain.TransactionBuilding;
using WalletWasabi.Blockchain.TransactionOutputs;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Client.Wallets.Exchange;
using WalletWasabi.Helpers;
using WalletWasabi.Rpc.JsonConverters;
using WalletWasabi.Userfacing;
using WalletWasabi.WabiSabi.Client;
using WalletWasabi.Wallets;

namespace WalletWasabi.Client;

public class Scheme
{
	private Env _env;
	private bool _initialized = false;
	private JsonSerializerSettings _defaultJsonSerializerSettings;

	public Action<string>? OnDisplay { get; set; }

	public Scheme(Global global)
	{
		var scriptsDir = Path.Combine(global.DataDir, "scripts");

		EnsureScriptsDirectory(scriptsDir);

		// Create IoCapabilities that only allows reading files by name from scripts directory
		var ioCapabilities = new IoCapabilities(
			OpenInput: name =>
			{
				// Ensure name is just a filename, not a path
				if (Path.GetFileName(name) != name)
				{
					throw new UnauthorizedAccessException(
						$"Access denied: only filenames are allowed, not paths.");
				}

				var fullPath = Path.Combine(scriptsDir, name);
				return new StreamReader(fullPath);
			},
			OpenOutput: null, // No file output allowed
			Console: TextWriter.Null // No console output
		);

		_env = Builtins.Global(ioCapabilities);

		// Register native functions
		RegisterNativeFunction("now", () => DateTime.Now);
		RegisterNativeFunction<string, object>("__get", GetterFn);
		RegisterNativeFunction("global", () => global);
		RegisterNativeFunction<object>("native->string", o => o?.ToString() ?? "");
		RegisterNativeFunction<Script>("script->address", s => s.GetDestinationAddress(global.Network)!);
		RegisterNativeFunction<ExtPubKey?>("extpubkey->string", e => e?.ToString(global.Network) ?? "");
		RegisterNativeFunction("wallets", () => global.WalletManager.GetWallets());
		RegisterNativeFunction<Wallet>("wallet-coins", w => w.Coins.AsAllCoinsView());

		RegisterNativeFunction<Wallet>("wallet-hdpubkeys", w => w.KeyManager.GetKeys());
		RegisterNativeFunction<Wallet>("wallet-transactions", w => w.GetTransactions());
		RegisterNativeFunction("fee-rate-estimations", () => global.Status.FeeRates?.Estimations ?? ImmutableSortedDictionary<int, FeeRate>.Empty);
		RegisterNativeFunction("exchange-rate-usd", () => global.Status.ExchangeRates.ForCurrency("USD")?.Rate);
		RegisterNativeFunction("tor-running?", () => global.Status.IsTorRunning);
		RegisterNativeFunction("tor-settings", () => global.TorSettings);
		RegisterNativeFunction("onion-service-uri", () => global.OnionServiceUri?.ToString() ?? "");
		RegisterNativeFunction<SmartTransaction>("broadcast-tx", tx =>
		{
			global.TransactionBroadcaster.SendTransactionAsync(tx).GetAwaiter().GetResult();
			return tx;
		});
		RegisterNativeFunction("connected-nodes", () => global.GetNodes());
		RegisterNativeFunction<Wallet>("__start_wallet", w =>
		{
			global.WalletManager.StartWalletAsync(w).GetAwaiter().GetResult();
			return w;
		});

		RegisterNativeFunction<string, Closure>("on",
			(eventName, func) => SubscribeEvent(global, eventName, func));
		RegisterNativeAction<object>("display", o => OnDisplay?.Invoke(o?.ToString() ?? ""));

		// Address generation functions
		RegisterNativeFunction<Wallet, string, bool, object>("generate-address",
			(wallet, label, taproot) =>
			{
				var scriptType = taproot ? ScriptPubKeyType.TaprootBIP86 : ScriptPubKeyType.Segwit;
				var hdKey = wallet.KeyManager.GetNextReceiveKey(new LabelsArray(label), scriptType);
				return hdKey;
			});

		// Transaction building: wallet, address, amount (BTC, 0 = send all remaining), fee-rate (sat/vB), coins (list or '()), subtractFee
		RegisterNativeFunction<Wallet, string, decimal, decimal, object, bool, object>("build-tx",
			(wallet, addressStr, amountBtc, feeRateSatPerVb, coins, subtractFee) =>
			{
				if (amountBtc < 0)
				{
					throw new ArgumentOutOfRangeException(nameof(amountBtc), "Amount cannot be negative. Use 0 to send all remaining.");
				}
				if (amountBtc == 0 && !subtractFee)
				{
					throw new ArgumentException("When amount is 0 (send all remaining) subtract-fee must be #t.");
				}

				var feeRate = new FeeRate(feeRateSatPerVb);

				// An empty scheme list '() is converted to #f, a non-empty one to an IEnumerable.
				var coinsList = coins is IEnumerable<object> cs ? cs.ToList() : [];
				if (amountBtc == 0 && coinsList.Count == 0)
				{
					throw new ArgumentException("Send all remaining requires an explicit, non-empty coin list.");
				}

				IEnumerable<OutPoint>? allowedInputs = null;
				if (coinsList.Count > 0)
				{
					allowedInputs = coinsList.Select(c =>
					{
						if (c is SmartCoin smartCoin)
						{
							return smartCoin.Outpoint;
						}
						throw new ArgumentException($"Expected SmartCoin but got {c.GetType().Name}");
					});
				}

				var moneyRequest = amountBtc == 0
					? MoneyRequest.CreateAllRemaining(subtractFee: true)
					: MoneyRequest.Create(Money.Coins(amountBtc), subtractFee);

				var payment = ParseAddress(addressStr, global.Network) switch
				{
					Address.Bitcoin bitcoin => new PaymentIntent(bitcoin.Address.ScriptPubKey, moneyRequest),
					Address.SilentPayment silentPayment => new PaymentIntent(silentPayment.Address, moneyRequest),
					var other => throw new ArgumentException($"Unsupported address type '{other.GetType().Name}'.")
				};

				var result = wallet.BuildTransaction(
					payment,
					FeeStrategy.CreateFromFeeRate(feeRate),
					allowUnconfirmed: true,
					allowedInputs: allowedInputs);

				// Sign the transaction only with the software signer. Hardware and watch-only wallets get it unsigned, as before.
				return wallet.KeyChain is WasabiSoftwareSigner signer ? result.SignAsync(signer, CancellationToken.None).GetAwaiter().GetResult().Transaction : result.Transaction;
			});

		// Parse an address (Bitcoin address, silent payment address or BIP21 URI)
		RegisterNativeFunction<string>("parse-address",
			addressStr => ParseAddress(addressStr, global.Network) switch
			{
				Address.Bitcoin bitcoin => (object)bitcoin.Address,
				Address.SilentPayment silentPayment => silentPayment.Address,
				var other => other
			});

		// Get address from HdPubKey
		RegisterNativeFunction<HdPubKey>("hdpubkey->address",
			key => key.GetAddress(global.Network));

		_defaultJsonSerializerSettings = CreateJsonSerializerSettings(global.Network);
	}

	private void RegisterNativeFunction(string name, Func<object?> fn)
	{
		_env.Define(name, new Primitive(name, _ => ConvertNativeToScheme(fn(), 0), 0));
	}

	private void RegisterNativeFunction<T>(string name, Func<T, object> fn)
	{
		_env.Define(name, new Primitive(name, args =>
		{
			var param = ConvertSchemeToNative(args[0]);
			return ConvertNativeToScheme(fn((T)param), 0);
		}, 1));
	}

	private void RegisterNativeAction<T>(string name, Action<T> fn)
	{
		_env.Define(name, new Primitive(name, args =>
		{
			var param = ConvertSchemeToNative(args[0]);
			fn((T)param);
			return Unspecified.Instance;
		}, 1));
	}

	private void RegisterNativeFunction<T0, T1>(string name, Func<T0, T1, object> fn)
	{
		_env.Define(name, new Primitive(name, args =>
		{
			var param0 = ConvertSchemeToNative(args[0]);
			var param1 = ConvertSchemeToNative(args[1]);
			return ConvertNativeToScheme(fn((T0)param0, (T1)param1), 0);
		}, 2));
	}

	private void RegisterNativeFunction<T0, T1, T2, TResult>(string name, Func<T0, T1, T2, TResult> fn)
	{
		_env.Define(name, new Primitive(name, args =>
		{
			var param0 = ConvertSchemeToNative(args[0]);
			var param1 = ConvertSchemeToNative(args[1]);
			var param2 = ConvertSchemeToNative(args[2]);
			return ConvertNativeToScheme(fn((T0)param0, (T1)param1, (T2)param2)!, 0);
		}, 3));
	}

	private void RegisterNativeFunction<T0, T1, T2, T3, T4, TResult>(string name, Func<T0, T1, T2, T3, T4, TResult> fn)
	{
		_env.Define(name, new Primitive(name, args =>
		{
			var param0 = ConvertSchemeToNative(args[0]);
			var param1 = ConvertSchemeToNative(args[1]);
			var param2 = ConvertSchemeToNative(args[2]);
			var param3 = ConvertSchemeToNative(args[3]);
			var param4 = ConvertSchemeToNative(args[4]);
			return ConvertNativeToScheme(fn((T0)param0, (T1)param1, (T2)param2, (T3)param3, (T4)param4)!, 0);
		}, 5));
	}

	private void RegisterNativeFunction<T0, T1, T2, T3, T4, T5, TResult>(string name, Func<T0, T1, T2, T3, T4, T5, TResult> fn)
	{
		_env.Define(name, new Primitive(name, args =>
		{
			var param0 = ConvertSchemeToNative(args[0]);
			var param1 = ConvertSchemeToNative(args[1]);
			var param2 = ConvertSchemeToNative(args[2]);
			var param3 = ConvertSchemeToNative(args[3]);
			var param4 = ConvertSchemeToNative(args[4]);
			var param5 = ConvertSchemeToNative(args[5]);
			return ConvertNativeToScheme(fn((T0)param0, (T1)param1, (T2)param2, (T3)param3, (T4)param4, (T5)param5)!, 0);
		}, 6));
	}

	private void RegisterNativeFunction<T0, T1, T2, T3, T4, T5, T6, TResult>(string name, Func<T0, T1, T2, T3, T4, T5, T6, TResult> fn)
	{
		_env.Define(name, new Primitive(name, args =>
		{
			var param0 = ConvertSchemeToNative(args[0]);
			var param1 = ConvertSchemeToNative(args[1]);
			var param2 = ConvertSchemeToNative(args[2]);
			var param3 = ConvertSchemeToNative(args[3]);
			var param4 = ConvertSchemeToNative(args[4]);
			var param5 = ConvertSchemeToNative(args[5]);
			var param6 = ConvertSchemeToNative(args[6]);
			return ConvertNativeToScheme(fn((T0)param0, (T1)param1, (T2)param2, (T3)param3, (T4)param4, (T5)param5, (T6)param6)!, 0);
		}, 7));
	}

	private static Address ParseAddress(string addressStr, Network network)
	{
		var result = AddressParser.Parse(addressStr, network);
		if (!result.IsOk)
		{
			throw new ArgumentException(result.Error);
		}

		// Unwrap BIP21 URIs to the inner address.
		return result.Value is Address.Bip21Uri bip21 ? bip21.Address : result.Value;
	}

	private Value ConvertNativeToScheme(object? obj, int depth)
	{
		if (depth++ >= 5)
		{
			throw new InvalidOperationException("Too deep data structure. Max depth is 5");
		}
		return obj switch
		{
			null => Nil.Instance,
			int or short or decimal or byte or long or float or double or uint or ulong or ushort =>
				new RealNumber(Convert.ToDouble(obj)),
			Enum e => new RealNumber(Convert.ToDouble(e)),
			string stringValue => new Str(stringValue),
			char characterValue => new Character(characterValue),
			bool booleanValue => NScheme.Boolean.Of(booleanValue),
			System.Collections.IEnumerable e when e is not string =>
				SExpr.FromArray(e.Cast<object>().Select(x => ConvertNativeToScheme(x, depth)).ToArray()),
			var o => new NativeObject(o)
		};
	}

	private object ConvertSchemeToNative(Value e) => ToNativeObject(e);

	private readonly Dictionary<(Type, string), MemberInfo> _accessors = new();

	private object GetterFn(string method, object instance)
	{
		var typ = instance.GetType();
		var key = (typ, method);
		if (!_accessors.TryGetValue(key, out var info))
		{
			var members = typ.GetMember(method,
				BindingFlags.GetProperty
				//| BindingFlags.InvokeMethod // disable because it could be dangerous
				| BindingFlags.Instance
				| BindingFlags.Public
				| BindingFlags.IgnoreCase);
			if (members is [])
			{
				throw new InvalidOperationException($"Member '{method}' not found");
			}
			info = members[0];

			// Check whitelist - verify (Type, PropertyName) is registered
			var isAllowed = false;
			for (var type = typ; type != null && !isAllowed; type = type.BaseType)
			{
				if (WasabiLibGenerator.AllowedAccessors.Contains((type, info.Name)))
				{
					isAllowed = true;
				}
			}
			if (!isAllowed)
			{
				throw new UnauthorizedAccessException(
					$"Access to '{info.Name}' on type '{typ.Name}' is not allowed");
			}

			_accessors.Add(key, info);
		}

		var result = info switch
		{
			MethodInfo mi => mi.Invoke(instance, []),
			PropertyInfo pi => pi.GetValue(instance),
			_ => throw new ArgumentOutOfRangeException()
		};
		return result!;
	}

	private object SubscribeEvent(Global global, string eventName, Closure func)
	{
		var eventType = Type.GetType($"WalletWasabi.Services.{eventName}, WalletWasabi", throwOnError: false) ??
			throw new ArgumentException($"event {eventName} does not exist");

		global.EventBus.Subscribe(eventType, arg => Interpreter.Apply(func, [ConvertNativeToScheme(arg, 0)]));
		return Unspecified.Instance;
	}

	public async Task<Value> ExecuteAsync(string prg)
	{
		await InitializeAsync().ConfigureAwait(false);

		// Run on the thread pool so slow native calls (e.g. broadcasting a tx over Tor)
		// cannot block the caller's thread (the UI thread in the GUI console).
		var result = await Task.Run(() => Interpreter.Run(prg, _env)).ConfigureAwait(false);
		return result;
	}

	private async Task InitializeAsync()
	{
		if (!_initialized)
		{
			await Task.Run(() => Interpreter.Run("(load \"Wasabilib.scm\")", _env)).ConfigureAwait(false);
			_initialized = true;
		}
	}

	private static void EnsureScriptsDirectory(string scriptsDir)
	{
		Directory.CreateDirectory(scriptsDir);

		var appSchemeDir = Path.Combine(EnvironmentHelpers.GetFullBaseDirectory(), "Scheme");
		string[] libraryFiles = ["Stdlib.scm"];

		// Library files are always overwritten so upgrades ship the latest versions.
		// User scripts in the same directory are left untouched.
		foreach (var fileName in libraryFiles)
		{
			var sourcePath = Path.Combine(appSchemeDir, fileName);
			if (File.Exists(sourcePath))
			{
				// Do not use File.Copy: on Unix it preserves the source's permission bits, and when
				// the app is installed from a read-only location (e.g. the Nix store, mode 0444) the
				// copy ends up read-only and can't be overwritten on the next start.
				// Deleting first also repairs read-only copies left behind by earlier versions
				// (unlinking only requires write access to the directory, not to the file).
				var destinationPath = Path.Combine(scriptsDir, fileName);
				if (File.Exists(destinationPath))
				{
					File.Delete(destinationPath);
				}
				File.WriteAllBytes(destinationPath, File.ReadAllBytes(sourcePath));
			}
		}

		var wasabiLibSourceCode = WasabiLibGenerator.Generate();
		File.WriteAllText(Path.Combine(scriptsDir, "Wasabilib.scm"), wasabiLibSourceCode);
	}

	private JsonSerializerSettings CreateJsonSerializerSettings(Network network)
	{
		var defaultSettings = new JsonSerializerSettings
		{
			NullValueHandling = NullValueHandling.Ignore,
			ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
			Formatting = Formatting.Indented,
			MaxDepth = 5,
			Converters = new List<JsonConverter>
			{
				new Uint256JsonConverter(),
				new OutPointAsTxoRefJsonConverter(),
				new BitcoinAddressJsonConverter(),
				new DestinationJsonConverter(network),
				new SmartTransactionJsonConverter(),
			}
		};
		Serializer.RegisterFrontConverters(defaultSettings, network);
		return defaultSettings;
	}

	public static object ToObject(object obj)
	{
		return obj switch
		{
			null => null!,
			decimal d => Math.Truncate(d) == d ? (int)d : d,
			int or short or byte or long or float or double or uint or ulong or ushort => obj,
			bool => obj,
			string => obj,
			char c => c.ToString(),
			IEnumerable<object> e => ToObjectEnumerable(e),
			DateTime dt => dt,
			uint256 i256 => i256,
			OutPoint op => op,
			BitcoinAddress addr => addr,
			IDestination dst => dst,
			SmartTransaction stx => stx,
			_ => "#<native>"
		};
	}

	private static object ToObjectEnumerable(IEnumerable<object> e)
	{
		var arr = e.ToArray();
		var dict = new Dictionary<string, object>(arr.Length);

		foreach (var item in arr)
		{
			if (item is IEnumerable<object> pair && pair.ToArray() is [string key, var value])
			{
				dict[key] = ToObject(value);
			}
			else
			{
				return arr.Select(ToObject).ToArray();
			}
		}

		return dict;
	}

	public string ToJson(Value e) =>
		JsonConvert.SerializeObject(ToObject(ToNativeObject(e)), _defaultJsonSerializerSettings);

	public static object ToNativeObject(Value e) =>
		e switch
		{
			IntegerNumber(var value) => (decimal)value,
			RationalNumber r => (decimal)r.Numerator / (decimal)r.Denominator,
			RealNumber(var value) => (decimal)value,
			Str s => s.Val,
			Character(var c) => c.ToString(),
			NScheme.Boolean b => b.Val,
			NativeObject o => o.Value,
			Symbol(var name) => name,
			Pair p => SExpr.Iterate(p).Select(ToNativeObject),
			Nil _ => false,
			Unspecified _ => "Done",
			Closure c => c,
			Primitive p => $"#{p.Name}",
			_ => throw new Exception($"Cannot convert {e.GetType().Name} to native object")
		};
}

// NativeObject value type to hold arbitrary .NET objects
public sealed record NativeObject(object Value) : Value;
