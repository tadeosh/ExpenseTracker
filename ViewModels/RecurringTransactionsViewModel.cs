using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ExpenseTracker.Helpers;
using ExpenseTracker.Models;
using ExpenseTracker.Resources.Strings;
using ExpenseTracker.Services.Interfaces;
using System.Collections.ObjectModel;
using System.Globalization;

namespace ExpenseTracker.ViewModels
{
    // Klasa pomocnicza do wyświetlania szablonów w UI ==============================
    public partial class RecurringTransactionDisplayItem : ObservableObject
    {
        public RecurringTransaction Transaction { get; }

        public int Id => Transaction.Id;
        public decimal Amount => Transaction.Amount;
        public string Description => Transaction.Description;
        public DateTime NextDueDate => Transaction.NextDueDate;

        // Zapewnia natychmiastowe odświeżenie UI po kliknięciu "Zawieś/Wznów"
        [ObservableProperty]
        public partial bool IsActive { get; set; }

        // Gotowy tekst łączący wartość i gramatykę, np. "2 tygodnie", "1 miesiąc"
        public string RecurrenceText =>
            $"{Transaction.RecurrenceInterval} {PluralizationHelper.GetUnitDisplayName(Transaction.RecurrenceUnit, Transaction.RecurrenceInterval)}";

        public RecurringTransactionDisplayItem(RecurringTransaction transaction)
        {
            Transaction = transaction;
            IsActive = transaction.IsActive;
        }
    }

    // ========================== klasa główna ViewModel dla strony szablonów cyklicznych ==========================
    public partial class RecurringTransactionsViewModel : ObservableObject
    {
        private readonly IDatabaseService _databaseService;
        private readonly IDialogService _dialogService;

        [ObservableProperty]
        public partial ObservableCollection<RecurringTransactionDisplayItem> Templates { get; set; } = new();

        public RecurringTransactionsViewModel(IDatabaseService databaseService, IDialogService dialogService)
        {
            _databaseService = databaseService ?? throw new ArgumentNullException(nameof(databaseService));
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        }

        public async Task LoadDataAsync()
        {
           var allTemplates = await _databaseService.GetRecurringTransactionsAsync();

            MainThread.BeginInvokeOnMainThread(() =>
            {
                // Mapowanie encji na modele widoku
                var displayItems = allTemplates
                    .Select(t => new RecurringTransactionDisplayItem(t))
                    .OrderByDescending(t => t.IsActive)
                    .ThenBy(t => t.NextDueDate);

                Templates = new ObservableCollection<RecurringTransactionDisplayItem>(displayItems);
            });
        }

        [RelayCommand]
        private async Task ToggleActiveStatusAsync(RecurringTransactionDisplayItem item)
        {
            ArgumentNullException.ThrowIfNull(item);

            var transaction = item.Transaction;

            if (transaction.IsActive)
            {
                transaction.IsActive = false;
                item.IsActive = false;

                await _databaseService.SaveRecurringTransactionAsync(transaction);
                return;
            }

            var sourceAccount = await _databaseService.GetAccountAsync(transaction.AccountId);

            if (sourceAccount is null)
            {
                await _dialogService.ShowAlertAsync(AppResources.Recurring_ActivationBlockedTitle, AppResources.Recurring_AccountNotFound, AppResources.Common_OK);
                return;
            }

            if (sourceAccount.ClosedDate.HasValue)
            {
                var message = string.Format(CultureInfo.CurrentCulture, AppResources.Recurring_ClosedSourceAccount, sourceAccount.Name);

                await _dialogService.ShowAlertAsync(AppResources.Recurring_ActivationBlockedTitle, message, AppResources.Common_OK);
                return;
            }

            if (transaction.Type == TransactionType.Transfer)
            {
                if (!transaction.DestinationAccountId.HasValue)
                {
                    await _dialogService.ShowAlertAsync(AppResources.Recurring_ActivationBlockedTitle, AppResources.Recurring_AccountNotFound, AppResources.Common_OK);
                    return;
                }

                var destinationAccount = await _databaseService.GetAccountAsync(transaction.DestinationAccountId.Value);

                if (destinationAccount is null)
                {
                    await _dialogService.ShowAlertAsync(AppResources.Recurring_ActivationBlockedTitle, AppResources.Recurring_AccountNotFound, AppResources.Common_OK);
                    return;
                }

                if (destinationAccount.ClosedDate.HasValue)
                {
                    var message = string.Format(CultureInfo.CurrentCulture, AppResources.Recurring_ClosedDestinationAccount, destinationAccount.Name);

                    await _dialogService.ShowAlertAsync(AppResources.Recurring_ActivationBlockedTitle, message, AppResources.Common_OK);
                    return;
                }
            }

            transaction.IsActive = true;
            item.IsActive = true;

            await _databaseService.SaveRecurringTransactionAsync(transaction);
        }

        [RelayCommand]
        private async Task DeleteTemplateAsync(RecurringTransactionDisplayItem item)
        {
            bool confirm = await Shell.Current.DisplayAlertAsync("Usuń", "Czy na pewno chcesz usunąć ten cykl?", "Tak", "Nie");
            if (!confirm) return;

            await _databaseService.DeleteRecurringTransactionAsync(item.Transaction);
            Templates.Remove(item);
        }

        [RelayCommand]
        private async Task EditTemplateAsync(RecurringTransactionDisplayItem item)
        {
            await Shell.Current.GoToAsync($"{nameof(Views.AddTransactionPage)}?EditRecurringId={item.Transaction.Id}");
        }

        [RelayCommand]
        private async Task AddNewAsync()
        {
            await Shell.Current.GoToAsync($"{nameof(Views.AddTransactionPage)}?IsRecurringDefault=True");
        }
    }

}
