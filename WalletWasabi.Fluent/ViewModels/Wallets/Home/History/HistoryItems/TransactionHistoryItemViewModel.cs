using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using WalletWasabi.Fluent.Extensions;
using WalletWasabi.Fluent.Models.Wallets;
using WalletWasabi.Logging;

namespace WalletWasabi.Fluent.ViewModels.Wallets.Home.History.HistoryItems;

public partial class TransactionHistoryItemViewModel : HistoryItemViewModelBase
{
	private IWalletModel _wallet;

	public TransactionHistoryItemViewModel(UiContext uiContext, IWalletModel wallet, RegularTransactionModel transaction) : base(uiContext, transaction)
	{
		_wallet = wallet;

		Transaction = transaction;
		CanBeSpedUp = transaction.CanSpeedUpTransaction && !IsChild;
		CanBeCancelled = transaction.CanCancelTransaction;
		ShowDetailsCommand = ReactiveCommand.Create(() => UiContext.Navigate().To().TransactionDetails(wallet, transaction));
		SpeedUpTransactionCommand = ReactiveCommand.CreateFromTask(async () => await OnSpeedUpTransactionAsync(transaction, CancellationToken.None), Observable.Return(CanBeSpedUp));
		CancelTransactionCommand = ReactiveCommand.CreateFromTask(async () => await OnCancelTransactionAsync(transaction, CancellationToken.None), Observable.Return(CanBeCancelled));
		HasBeenSpedUp = transaction.HasBeenSpedUp;
	}

	public override RegularTransactionModel Transaction { get; }

	public bool TransactionOperationsVisible => CanBeCancelled || CanBeSpedUp;

	private async Task OnSpeedUpTransactionAsync(RegularTransactionModel transaction, CancellationToken cancellationToken)
	{
		try
		{
			var info = await _wallet.Transactions.CreateSpeedUpTransactionAsync(transaction, cancellationToken);
			UiContext.Navigate().To().SpeedUpTransactionDialog(_wallet, info.Result, info.AreWePayingTheFee);
		}
		catch (Exception ex)
		{
			Logger.LogError(ex);
			UiContext.Navigate().To().ShowErrorDialog(ex.ToUserFriendlyString(), "Speed Up failed", "Wasabi could not initiate the transaction speed up process.");
		}
	}

	private async Task OnCancelTransactionAsync(RegularTransactionModel transaction, CancellationToken cancellationToken)
	{
		try
		{
			var cancellingTransaction = await _wallet.Transactions.CreateCancellingTransactionAsync(transaction, cancellationToken);
			UiContext.Navigate().To().CancelTransactionDialog(_wallet, cancellingTransaction);
		}
		catch (Exception ex)
		{
			Logger.LogError(ex);
			UiContext.Navigate().To().ShowErrorDialog(ex.ToUserFriendlyString(), "Cancel failed", "Wasabi could not initiate the cancelling process.");
		}
	}
}
