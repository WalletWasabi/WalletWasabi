using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using NBitcoin;
using WalletWasabi.Client.Wallets.Exchange;
using WalletWasabi.Extensions;
using WalletWasabi.Fluent.Controls;
using WalletWasabi.Fluent.Extensions;
using WalletWasabi.Fluent.Helpers;
using WalletWasabi.Fluent.Infrastructure;
using WalletWasabi.Fluent.Models.Wallets;
using WalletWasabi.Fluent.Validation;
using WalletWasabi.Fluent.ViewModels.Dialogs.Authorization;
using WalletWasabi.Fluent.ViewModels.Navigation;
using WalletWasabi.Logging;
using WalletWasabi.Userfacing;
using WalletWasabi.WabiSabi.Client.Batching;
using Address = WalletWasabi.Userfacing.Address;
using Constants = WalletWasabi.Helpers.Constants;

namespace WalletWasabi.Fluent.ViewModels.Wallets.CoinJoinPayment;

/// <summary>
/// Queues a payment to be made in one of the wallet's next coinjoins.
/// Unlike the Send flow, it does not pause coinjoins: they are what makes the payment.
/// </summary>
[NavigationMetaData(Title = "Send in Coinjoin", NavigationTarget = NavigationTarget.DialogScreen)]
public partial class SendInCoinJoinViewModel : RoutableViewModel
{
	private readonly IWalletModel _walletModel;
	private readonly WalletCoinjoinModel _coinjoin;
	private readonly ShowQrCodeCameraDialog _showQrCodeCameraDialog;
	private readonly bool _returnToCaller;
	private Address? _parsedAddress;

	[AutoNotify] private string _to = "";
	[AutoNotify] private decimal? _amountBtc;
	[AutoNotify] private bool _isFixedAmount;
	[AutoNotify] private ExchangeRate _exchangeRate;
	[AutoNotify] private bool _conversionReversed;
	[AutoNotify] private Amount? _balance;
	[AutoNotify] private string? _fiatContent;
	[AutoNotify] private string? _bitcoinContent;

	/// <param name="returnToCaller">True when opened from another page (e.g. the list of coinjoin payments), so the flow goes back to it once the payment is queued.</param>
	public SendInCoinJoinViewModel(UiContext uiContext, IWalletModel walletModel, ShowQrCodeCameraDialog showQrCodeCameraDialog, bool returnToCaller) : base(uiContext)
	{
		_walletModel = walletModel;
		_coinjoin = walletModel.Coinjoin ?? throw new InvalidOperationException("Coinjoin is not available for this wallet.");
		_showQrCodeCameraDialog = showQrCodeCameraDialog;
		_returnToCaller = returnToCaller;

		_exchangeRate = UiContext.Services.GetExchangeRate();
		_conversionReversed = UiContext.Services.GetSendAmountConversionReversed();

		SetupCancel(enableCancel: true, enableCancelOnEscape: true, enableCancelOnPressed: true);
		EnableBack = returnToCaller;

		this.ValidateProperty(x => x.To, ValidateToField);
		this.ValidateProperty(x => x.AmountBtc, ValidateAmount);

		this.WhenAnyValue(x => x.To)
			.Skip(1)
			.ObserveOn(RxApp.MainThreadScheduler)
			.Subscribe(HandleAddressChange);

		this.WhenAnyValue(x => x.ConversionReversed)
			.Skip(1)
			.Subscribe(x => UiContext.Services.SetSendAmountConversionReversed(x));

		var canContinue = this.WhenAnyValue(x => x.To, x => x.AmountBtc)
			.Select(_ => !string.IsNullOrWhiteSpace(To) && AmountBtc > 0 && !Validations.AnyErrors);

		NextCommand = ReactiveCommand.CreateFromTask(OnNextAsync, canContinue);
		PasteCommand = ReactiveCommand.CreateFromTask(OnPasteAsync);
		AutoPasteCommand = ReactiveCommand.CreateFromTask(OnAutoPasteAsync);
		QrCommand = ReactiveCommand.CreateFromTask(ShowQrCameraDialogAsync);
		PasteFromClipboardCommand = ReactiveCommand.CreateFromTask<object>(PasteFromClipboardAsync);
	}

	public bool IsQrButtonVisible => UiContext.QrCodeReader.IsPlatformSupported;

	public ICommand PasteCommand { get; }

	public ICommand AutoPasteCommand { get; }

	public ICommand QrCommand { get; }

	public ICommand PasteFromClipboardCommand { get; }

	private async Task OnNextAsync()
	{
		if (AmountBtc is not { } amountBtc || _parsedAddress is not { } parsedAddress)
		{
			return;
		}

		IDestination? destination = parsedAddress switch
		{
			Address.Bitcoin bitcoin => bitcoin.Address,
			Address.Bip21Uri { Address: Address.Bitcoin bitcoin } => bitcoin.Address,
			_ => null
		};

		if (destination is null || !await AuthorizeAsync())
		{
			return;
		}

		try
		{
			_coinjoin.AddPayment(destination, new Money(amountBtc, MoneyUnit.BTC));
		}
		catch (Exception ex)
		{
			Logger.LogError(ex);
			await ShowErrorAsync(Title, ex.ToUserFriendlyString(), "Wasabi was unable to queue the payment.");
			return;
		}

		if (_returnToCaller)
		{
			Navigate().Back();
		}
		else
		{
			Navigate().To().SendSuccess(
				finalTransaction: null,
				title: "Payment queued",
				caption: "The payment will be made in one of your next coinjoins.");
		}
	}

	private async Task<bool> AuthorizeAsync()
	{
		if (!_walletModel.Auth.HasPassword)
		{
			return true;
		}

		var authDialog = new PasswordAuthDialogViewModel(UiContext, _walletModel, "Queue payment");
		var authDialogResult = await NavigateDialogAsync(authDialog, authDialog.DefaultTarget, NavigationMode.Clear);
		return authDialogResult.Result;
	}

	private void HandleAddressChange(string? text)
	{
		text = text?.Trim();

		// Skip if this is the canonical form of the address we already parsed.
		if (text == _parsedAddress?.ToCanonicalAddress(_walletModel.Network))
		{
			return;
		}

		IsFixedAmount = false;

		if (string.IsNullOrEmpty(text))
		{
			_parsedAddress = null;
			return;
		}

		var parseResult = AddressParser.Parse(text, _walletModel.Network);
		if (!parseResult.IsOk)
		{
			_parsedAddress = null;
			return;
		}

		_parsedAddress = parseResult.Value;

		switch (parseResult.Value)
		{
			case Address.Bip21Uri bip21:
				To = bip21.Address.ToWif(_walletModel.Network);

				if (bip21.Amount is not null)
				{
					AmountBtc = bip21.Amount;
					IsFixedAmount = true;
				}
				break;

			case Address.Bitcoin bitcoin:
				To = bitcoin.Address.ToString();
				break;

			case Address.SilentPayment silentPayment:
				To = silentPayment.Address.ToWip(_walletModel.Network);
				break;
		}
	}

	private void ValidateToField(IValidationErrors errors)
	{
		if (string.IsNullOrWhiteSpace(To))
		{
			return;
		}

		var parseResult = AddressParser.Parse(To.Trim(), _walletModel.Network);
		if (!parseResult.IsOk)
		{
			errors.Add(ErrorSeverity.Error, parseResult.Error);
			return;
		}

		if (parseResult.Value is Address.SilentPayment or Address.Bip21Uri { Address: Address.SilentPayment })
		{
			errors.Add(ErrorSeverity.Error, "Silent payments are not supported for coinjoin payments.");
		}
	}

	private void ValidateAmount(IValidationErrors errors)
	{
		if (AmountBtc is not { } amountBtc)
		{
			return;
		}

		var minimumAmountBtc = PaymentBatch.MinimumPaymentAmount.ToDecimal(MoneyUnit.BTC);

		if (amountBtc > Constants.MaximumNumberOfBitcoins)
		{
			errors.Add(ErrorSeverity.Error, "Amount must be less than the total supply of BTC.");
		}
		else if (amountBtc <= 0)
		{
			errors.Add(ErrorSeverity.Error, "Amount must be more than 0 BTC.");
		}
		else if (amountBtc < minimumAmountBtc)
		{
			errors.Add(ErrorSeverity.Error, $"Coinjoin payments must be at least {minimumAmountBtc} BTC.");
		}
		else if (Balance is { } balance && amountBtc >= balance.Btc.ToDecimal(MoneyUnit.BTC))
		{
			// The coinjoin's mining fees are paid by the wallet too, so the whole balance can't be paid.
			errors.Add(ErrorSeverity.Error, "Insufficient funds to cover the amount and the coinjoin fees.");
		}
	}

	private async Task OnAutoPasteAsync()
	{
		if (string.IsNullOrEmpty(To) && UiContext.ApplicationSettings.AutoPaste)
		{
			var text = await GetClipboardTextAsync();
			if (AddressParser.Parse(text, _walletModel.Network).IsOk)
			{
				To = text;
			}
		}
	}

	private async Task OnPasteAsync()
	{
		To = await GetClipboardTextAsync();
	}

	private static async Task<string> GetClipboardTextAsync()
	{
		var text = await ApplicationHelper.GetTextAsync();
		return text.WithoutWhitespace();
	}

	private async Task ShowQrCameraDialogAsync()
	{
		var text = await _showQrCodeCameraDialog(this, _walletModel.Network);

		if (!string.IsNullOrWhiteSpace(text))
		{
			To = text;
		}
	}

	private async Task PasteFromClipboardAsync(object? parameter)
	{
		if (parameter is not DualCurrencyEntryBox box)
		{
			return;
		}

		var content = await ApplicationHelper.GetTextAsync();

		if (box.IsFiat)
		{
			if (ClipboardObserver.ParseToFiat(content) is { } fiat)
			{
				FiatContent = fiat.ToString("0.00");
			}
		}
		else if (Balance is { } balance && ClipboardObserver.ParseToBtc(content, balance.Btc) is { } btc)
		{
			BitcoinContent = btc;
		}
	}

	protected override void OnNavigatedTo(bool isInHistory, CompositeDisposable disposables)
	{
		// Refresh in case the rate changed while we were not subscribed.
		ExchangeRate = UiContext.Services.GetExchangeRate();

		UiContext.Services.EventBus
			.Subscribe<ExchangeRatesChanged>(_ => ExchangeRate = UiContext.Services.GetExchangeRate())
			.DisposeWith(disposables);

		_walletModel.Balances
			.Subscribe(x => Balance = x)
			.DisposeWith(disposables);

		if (!isInHistory)
		{
			To = "";
			AmountBtc = null;
			IsFixedAmount = false;
			ClearValidations();
		}

		RxApp.MainThreadScheduler.Schedule(async () => await OnAutoPasteAsync());

		base.OnNavigatedTo(isInHistory, disposables);
	}
}
