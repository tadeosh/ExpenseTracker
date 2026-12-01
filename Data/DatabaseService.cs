using ExpenseTracker.Helpers;
using ExpenseTracker.Models;
using ExpenseTracker.Models.Backup;
using ExpenseTracker.Services;
using ExpenseTracker.Services.Interfaces;
using Microsoft.Extensions.Logging;
using SQLite;

namespace ExpenseTracker.Data
{
    public partial class DatabaseService : IDatabaseService
    {
        private SQLiteAsyncConnection _database = null!;
        private readonly string? _databasePasswordOverride;
        private string? _databasePath;

        public DatabaseService()
        {
        }

        internal DatabaseService(SQLiteAsyncConnection database)
        {
            _database = database ?? throw new ArgumentNullException(nameof(database));
            _databasePath = database.DatabasePath;
        }

        internal DatabaseService(SQLiteAsyncConnection database, string databasePassword)
        {
            _database = database ?? throw new ArgumentNullException(nameof(database));

            ArgumentException.ThrowIfNullOrWhiteSpace(databasePassword);

            _databasePasswordOverride = databasePassword;
            _databasePath = database.DatabasePath;
        }

        //do backupu
        //private readonly SemaphoreSlim _initializationLock = new(1, 1);
        //private async Task CloseConnectionAsync()
        //{
        //    if (_database is null)
        //        return;

        //    await _database.CloseAsync();

        //    _database = null!;
        //}

        // Inicjalizacja bazy danych (tworzenie pliku i tabel z szyfrowaniem SQLCipher)
        private async Task InitAsync()
        {
            if (_database is not null)
                return;

            await _initializationLock.WaitAsync();

            try
            {
                if (_database is not null)
                    return;

                var dbPassword = await GetActiveDatabasePasswordAsync();

                if (string.IsNullOrWhiteSpace(dbPassword))
                    throw new InvalidOperationException("Brak głównego hasła do bazy danych.");

                var options = new SQLiteConnectionString(DatabasePath, true, key: dbPassword);

                _database = new SQLiteAsyncConnection(options);

                await InitializeSchemaAsync();

                _logger.LogInformation(
                    "Baza danych została zainicjalizowana. Ścieżka: {DatabasePath}, wersja schematu: {SchemaVersion}.",
                    DatabasePath,
                    CurrentSchemaVersion);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Nie udało się zainicjalizować bazy danych.");

                await ResetConnectionAfterInitializationFailureAsync();

                throw;
            }
            finally
            {
                _initializationLock.Release();
            }
        }

        // ==========================================
        // OPERACJE DLA KONT (ACCOUNTS)
        // ==========================================

        public async Task<List<Account>> GetAccountsAsync(bool includeClosed = false)
        {
            await InitAsync();
            var query = _database.Table<Account>();

            if (!includeClosed)
                query = query.Where(account => account.ClosedDate == null);

            return await query.ToListAsync();
            //return await _database.Table<Account>().ToListAsync();
        }

        public async Task<bool> HasAccountTransactionsAsync(int accountId)
        {
            await InitAsync();

            var transaction = await _database
                .Table<Transaction>()
                .Where(t =>
                    t.AccountId == accountId ||
                    t.DestinationAccountId == accountId)
                .FirstOrDefaultAsync();

            return transaction is not null;
        }

        public async Task<Account> GetAccountAsync(int id)
        {
            await InitAsync();
            return await _database.Table<Account>().FirstOrDefaultAsync(a => a.Id == id) ?? throw new Exception($"Nie znaleziono konta o Id {id}");
        }

        public async Task<DateTime?> GetEarliestAccountTransactionDateAsync(int accountId)
        {
            await InitAsync();

            var earliestTransaction = await _database.Table<Transaction>()
                .Where(t => t.AccountId == accountId || t.DestinationAccountId == accountId)
                .OrderBy(t => t.Date)
                .FirstOrDefaultAsync();

            return earliestTransaction?.Date.Date;
        }

        public async Task<int> SaveAccountAsync(Account account)
        {
            ArgumentNullException.ThrowIfNull(account);

            await InitAsync();

            if (account.Id != 0)
                return await _database.UpdateAsync(account);

            return await _database.InsertAsync(account);
        }

        public async Task<int> DeleteAccountAsync(Account account)
        {
            ArgumentNullException.ThrowIfNull(account);

            await InitAsync();

            var hasTransactions = await HasAccountTransactionsAsync(account.Id);

            if (hasTransactions)
            {
                throw new InvalidOperationException(
                    "Nie można usunąć konta posiadającego historię transakcji.");
            }

            return await _database.DeleteAsync(account);
        }


        public async Task<AccountCloseCheckResult> CanCloseAccountAsync(int accountId)
        {
            await InitAsync();

            var account = await _database.Table<Account>().FirstOrDefaultAsync(x => x.Id == accountId);

            if (account is null)
                throw new InvalidOperationException($"Nie znaleziono konta o Id {accountId}.");

            var asOfDate = DateTime.Today;

            var rawBalance = await GetAccountBalanceAsOfAsync(account, asOfDate);
            var currentBalance = MoneyMath.RoundAmount(rawBalance);

            var hasFutureTransactions = await HasAccountTransactionsAfterAsync(account.Id, asOfDate);
            var hasActiveRecurringTransactions = await HasActiveRecurringTransactionForAccountAsync(account.Id, asOfDate);

            var canClose =
                currentBalance == 0m &&
                !hasFutureTransactions &&
                !hasActiveRecurringTransactions;

            return new AccountCloseCheckResult(
                CanClose: canClose,
                CurrentBalance: currentBalance,
                Currency: account.Currency,
                HasFutureTransactions: hasFutureTransactions,
                HasActiveRecurringTransactions: hasActiveRecurringTransactions);
        }

        private async Task<decimal> GetAccountBalanceAsOfAsync(Account account, DateTime asOfDate)
        {
            ArgumentNullException.ThrowIfNull(account);

            var normalizedDate = asOfDate.Date;
            var endExclusive = normalizedDate.AddDays(1);
            var balance = MoneyMath.RoundAmount(account.InitialBalance);

            var transactions = await _database.Table<Transaction>()
                .Where(transaction =>
                    transaction.Date < endExclusive &&
                    (transaction.AccountId == account.Id || transaction.DestinationAccountId == account.Id))
                .ToListAsync();

            foreach (var transaction in transactions)
            {
                if (account.InitialBalanceDate.HasValue && transaction.Date < account.InitialBalanceDate.Value.Date)
                    continue;

                if (transaction.Type == TransactionType.Income && transaction.AccountId == account.Id)
                {
                    balance += MoneyMath.RoundAmount(transaction.Amount);
                    continue;
                }

                if (transaction.Type == TransactionType.Expense && transaction.AccountId == account.Id)
                {
                    balance -= MoneyMath.RoundAmount(transaction.Amount);
                    continue;
                }

                if (transaction.Type == TransactionType.Transfer && transaction.AccountId == account.Id)
                {
                    balance -= MoneyMath.RoundAmount(transaction.Amount);
                    continue;
                }

                if (transaction.Type == TransactionType.Transfer && transaction.DestinationAccountId == account.Id)
                {
                    var receivedAmount = transaction.ExchangeRate.HasValue && transaction.ExchangeRate.Value > 0m
                        ? MoneyMath.ConvertTransferAmount(transaction.Amount, transaction.ExchangeRate.Value)
                        : MoneyMath.RoundAmount(transaction.Amount);

                    balance += receivedAmount;
                }
            }

            return MoneyMath.RoundAmount(balance);
        }

        private async Task<bool> HasAccountTransactionsAfterAsync(int accountId, DateTime asOfDate)
        {
            var nextDay = asOfDate.Date.AddDays(1);

            var futureTransaction = await _database.Table<Transaction>()
                .Where(transaction =>
                    transaction.Date >= nextDay &&
                    (transaction.AccountId == accountId || transaction.DestinationAccountId == accountId))
                .FirstOrDefaultAsync();

            return futureTransaction is not null;
        }

        private async Task<bool> HasActiveRecurringTransactionForAccountAsync(int accountId, DateTime asOfDate)
        {
            var nextDay = asOfDate.Date.AddDays(1);

            var recurringTransactions = await _database.Table<RecurringTransaction>()
                .Where(recurring => recurring.IsActive &&
                    (recurring.AccountId == accountId || recurring.DestinationAccountId == accountId))
                .ToListAsync();

            foreach (var recurring in recurringTransactions)
            {
                if (recurring.RecurrenceInterval <= 0)
                    continue;

                var nextDueDate = recurring.NextDueDate.Date;

                if (recurring.EndDate.HasValue && nextDueDate > recurring.EndDate.Value.Date)
                    continue;

                if (nextDueDate >= nextDay)
                    return true;

                while (nextDueDate <= asOfDate.Date)
                {
                    nextDueDate = RecurringTransactionEngine.CalculateNextDate(nextDueDate, recurring.RecurrenceInterval, recurring.RecurrenceUnit);

                    if (recurring.EndDate.HasValue && nextDueDate > recurring.EndDate.Value.Date)
                        break;
                }

                if (nextDueDate >= nextDay && (!recurring.EndDate.HasValue || nextDueDate <= recurring.EndDate.Value.Date))
                    return true;
            }

            return false;
        }

        public async Task<int> CloseAccountAsync(Account account, DateTime closedDate)
        {
            ArgumentNullException.ThrowIfNull(account);

            await InitAsync();

            if (account.Id <= 0)
                throw new ArgumentException("Nie można zamknąć konta, które nie zostało zapisane.", nameof(account));

            var storedAccount = await _database.Table<Account>().FirstOrDefaultAsync(x => x.Id == account.Id);

            if (storedAccount is null)
                throw new InvalidOperationException($"Nie znaleziono konta o Id {account.Id}.");

            if (storedAccount.ClosedDate.HasValue)
                throw new InvalidOperationException("Konto jest już zamknięte.");

            if (!storedAccount.InitialBalanceDate.HasValue)
                throw new InvalidOperationException("Nie można zamknąć konta bez określonej daty salda początkowego.");

            var normalizedClosedDate = closedDate.Date;

            if (normalizedClosedDate < storedAccount.InitialBalanceDate.Value.Date)
                throw new InvalidOperationException("Data zamknięcia konta nie może być wcześniejsza niż data salda początkowego.");

            if (normalizedClosedDate > DateTime.Today)
                throw new InvalidOperationException("Data zamknięcia konta nie może być późniejsza niż dzisiaj.");

            var closeCheck = await CanCloseAccountAsync(storedAccount.Id);

            if (closeCheck.CurrentBalance != 0m)
                throw new InvalidOperationException($"Nie można zamknąć konta z niezerowym saldem: {closeCheck.CurrentBalance:N2} {closeCheck.Currency}.");

            if (closeCheck.HasFutureTransactions)
                throw new InvalidOperationException("Nie można zamknąć konta posiadającego transakcje zaplanowane po dacie zamknięcia.");

            if (closeCheck.HasActiveRecurringTransactions)
                throw new InvalidOperationException("Nie można zamknąć konta używanego przez aktywną transakcję cykliczną.");

            storedAccount.ClosedDate = normalizedClosedDate;

            var result = await _database.UpdateAsync(storedAccount);

            account.ClosedDate = storedAccount.ClosedDate;

            return result;
        }

        public async Task<int> ReopenAccountAsync(Account account)
        {
            ArgumentNullException.ThrowIfNull(account);

            await InitAsync();

            account.ClosedDate = null;

            return await _database.UpdateAsync(account);
        }

        // ==========================================
        // OPERACJE DLA TRANSAKCJI (TRANSACTIONS)
        // ==========================================

        public async Task<Transaction?> GetTransactionAsync(int id)
        {
            await InitAsync();
            return await _database.Table<Transaction>().FirstOrDefaultAsync(t => t.Id == id);
        }

        public async Task<List<Transaction>> GetTransactionsAsync()
        {
            await InitAsync();
            return await _database.Table<Transaction>().ToListAsync();
        }

        public async Task<int> SaveTransactionAsync(Transaction transaction)
        {
            await InitAsync();

            if (transaction.Id != 0)
            {
                return await _database.UpdateAsync(transaction);
            }
            else
            {
                return await _database.InsertAsync(transaction);
            }
        }

        public async Task<int> DeleteTransactionAsync(Transaction transaction)
        {
            await InitAsync();
            return await _database.DeleteAsync(transaction);
        }

        // Pobiera X najnowszych transakcji do podglądu na stronie głównej
        public async Task<List<Transaction>> GetRecentTransactionsAsync(int limit = 10)
        {
            await InitAsync();
            return await _database.Table<Transaction>()
                                  .OrderByDescending(t => t.Date)
                                  .Take(limit)
                                  .ToListAsync();
        }

        //= pobieranie  ostatnich transakcji z pełnymi danymi (JOIN z kategorią, projektem i kontem)
        public async Task<List<TransactionDetailDto>> GetRecentTransactionsWithDetailsAsync(int limit = 30)
        {
            await InitAsync();

            var sql = @"
                WITH Perspectives AS (
                -- 1. Zwykłe Przychody (1) i Wydatki (0)
                SELECT 
                    t.Id, t.Amount, t.Date, t.Description, t.Type, t.AccountId,
                    c.Name AS CategoryName, p.Name AS ProjectName, a.Name AS AccountName,
                    CASE WHEN t.Type = 0 THEN -t.Amount ELSE t.Amount END AS SignedAmount,
                    0 AS IsTransferIn,
                    a.Currency AS AccountCurrency -- NOWOŚĆ
                FROM ""Transaction"" t
                LEFT JOIN Category c ON t.CategoryId = c.Id
                LEFT JOIN Project p ON t.ProjectId = p.Id
                LEFT JOIN Account a ON t.AccountId = a.Id
                WHERE t.Type IN (0, 1)

                UNION ALL

                -- 2. Transfery WYCHODZĄCE (Perspektywa Konta Źródłowego)
                SELECT 
                    t.Id, t.Amount, t.Date, t.Description, t.Type, t.AccountId,
                    c.Name AS CategoryName, p.Name AS ProjectName, a.Name AS AccountName,
                    -t.Amount AS SignedAmount,
                    0 AS IsTransferIn,
                    a.Currency AS AccountCurrency -- NOWOŚĆ
                FROM ""Transaction"" t
                LEFT JOIN Category c ON t.CategoryId = c.Id
                LEFT JOIN Project p ON t.ProjectId = p.Id
                LEFT JOIN Account a ON t.AccountId = a.Id
                WHERE t.Type = 2

                UNION ALL

               -- 3. Transfery PRZYCHODZĄCE (Perspektywa Konta Docelowego + Kurs)
                SELECT
                    t.Id,
                    CASE
                        WHEN t.ExchangeRate IS NOT NULL AND t.ExchangeRate > 0
                            THEN ROUND(t.Amount * (1.0 / t.ExchangeRate), 2)
                        ELSE ROUND(t.Amount, 2)
                    END AS Amount,
                    t.Date,
                    t.Description,
                    t.Type,
                    t.DestinationAccountId AS AccountId,
                    c.Name AS CategoryName,
                    p.Name AS ProjectName,
                    aDest.Name AS AccountName,
                    CASE
                        WHEN t.ExchangeRate IS NOT NULL AND t.ExchangeRate > 0
                            THEN ROUND(t.Amount * (1.0 / t.ExchangeRate), 2)
                        ELSE ROUND(t.Amount, 2)
                    END AS SignedAmount,
                    1 AS IsTransferIn,
                    aDest.Currency AS AccountCurrency
                FROM ""Transaction"" t
                LEFT JOIN Category c ON t.CategoryId = c.Id
                LEFT JOIN Project p ON t.ProjectId = p.Id
                LEFT JOIN Account aDest ON t.DestinationAccountId = aDest.Id
                WHERE t.Type = 2 AND t.DestinationAccountId IS NOT NULL
            )
            SELECT 
                Id, Amount, Date, Description, Type, AccountId,
                IFNULL(CategoryName, '-') AS CategoryName,
                IFNULL(ProjectName, '-') AS ProjectName,
                IFNULL(AccountName, '-') AS AccountName,
                SignedAmount,
                IsTransferIn,
                AccountCurrency -- NOWOŚĆ W GŁÓWNYM SELECT
                FROM Perspectives
                ORDER BY Date DESC, Id DESC
                LIMIT ?";

            return await _database.QueryAsync<TransactionDetailDto>(sql, limit);
        }

        public async Task<Dictionary<int, decimal>> GetAllAccountBalancesAsync()
        {
            await InitAsync();

            try
            {
                var accounts = await _database.Table<Account>().ToListAsync();

                var result = accounts.ToDictionary(account => account.Id, account => MoneyMath.RoundAmount(account.InitialBalance));

                var incomesQuery = @"
            SELECT
                t.AccountId,
                SUM(ROUND(t.Amount, 2)) AS Total
            FROM ""Transaction"" t
            INNER JOIN Account a ON a.Id = t.AccountId
            WHERE t.Type = ?
              AND (
                    a.InitialBalanceDate IS NULL
                    OR t.Date >= a.InitialBalanceDate
                  )
            GROUP BY t.AccountId";

                var incomes = await _database.QueryAsync<BalanceResult>(incomesQuery, (int)TransactionType.Income);

                foreach (var income in incomes)
                {
                    if (result.ContainsKey(income.AccountId))
                        result[income.AccountId] += MoneyMath.RoundAmount(income.Total);
                }

                var expensesQuery = @"
            SELECT
                t.AccountId,
                SUM(ROUND(t.Amount, 2)) AS Total
            FROM ""Transaction"" t
            INNER JOIN Account a ON a.Id = t.AccountId
            WHERE t.Type = ?
              AND (
                    a.InitialBalanceDate IS NULL
                    OR t.Date >= a.InitialBalanceDate
                  )
            GROUP BY t.AccountId";

                var expenses = await _database.QueryAsync<BalanceResult>(expensesQuery, (int)TransactionType.Expense);

                foreach (var expense in expenses)
                {
                    if (result.ContainsKey(expense.AccountId))
                        result[expense.AccountId] -= MoneyMath.RoundAmount(expense.Total);
                }

                var transfersOutQuery = @"
            SELECT
                t.AccountId,
                SUM(ROUND(t.Amount, 2)) AS Total
            FROM ""Transaction"" t
            INNER JOIN Account a ON a.Id = t.AccountId
            WHERE t.Type = ?
              AND (
                    a.InitialBalanceDate IS NULL
                    OR t.Date >= a.InitialBalanceDate
                  )
            GROUP BY t.AccountId";

                var transfersOut = await _database.QueryAsync<BalanceResult>(transfersOutQuery, (int)TransactionType.Transfer);

                foreach (var transferOut in transfersOut)
                {
                    if (result.ContainsKey(transferOut.AccountId))
                        result[transferOut.AccountId] -= MoneyMath.RoundAmount(transferOut.Total);
                }

                var transfersInQuery = @"
            SELECT
                t.DestinationAccountId AS AccountId,
                SUM(
                    CASE
                        WHEN t.ExchangeRate IS NOT NULL AND t.ExchangeRate > 0
                            THEN ROUND(t.Amount * (1.0 / t.ExchangeRate), 2)
                        ELSE ROUND(t.Amount, 2)
                    END
                ) AS Total
            FROM ""Transaction"" t
            INNER JOIN Account a ON a.Id = t.DestinationAccountId
            WHERE t.Type = ?
              AND t.DestinationAccountId IS NOT NULL
              AND (
                    a.InitialBalanceDate IS NULL
                    OR t.Date >= a.InitialBalanceDate
                  )
            GROUP BY t.DestinationAccountId";

                var transfersIn = await _database.QueryAsync<BalanceResult>(transfersInQuery, (int)TransactionType.Transfer);

                foreach (var transferIn in transfersIn)
                {
                    if (result.ContainsKey(transferIn.AccountId))
                        result[transferIn.AccountId] += MoneyMath.RoundAmount(transferIn.Total);
                }

                foreach (var accountId in result.Keys.ToList())
                    result[accountId] = MoneyMath.RoundAmount(result[accountId]);

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Błąd podczas obliczania sald kont.");
                throw;
            }
        }

        public async Task<List<Transaction>> GetFilteredTransactionsAsync(
            int? accountId, int? categoryId, int? projectId, decimal? minAmount, decimal? maxAmount, DateTime? startDate=null, DateTime? endDate=null)
        {
            await InitAsync();

            // Startujemy zapytanie (jeszcze nie idzie do bazy)
            var query = _database.Table<Transaction>();

            // Dynamicznie doklejamy warunki WHERE w SQL, jeśli parametry nie są nullami
            if (accountId.HasValue)
                query = query.Where(t => t.AccountId == accountId.Value);

            if (categoryId.HasValue)
                query = query.Where(t => t.CategoryId == categoryId.Value);

            if (projectId.HasValue)
                query = query.Where(t => t.ProjectId == projectId.Value);

            if (minAmount.HasValue)
                query = query.Where(t => t.Amount >= minAmount.Value);

            if (maxAmount.HasValue)
                query = query.Where(t => t.Amount <= maxAmount.Value);
            if (startDate.HasValue) query = query.Where(t => t.Date >= startDate.Value);
            if (endDate.HasValue) query = query.Where(t => t.Date <= endDate.Value);

            // Dopiero tutaj faktycznie wysyłamy zapytanie do bazy i pobieramy WĄSKI wycinek danych!
            return await query.ToListAsync();
        }

        public async Task<List<TransactionDetailDto>> GetTransactionsWithDetailsAsync(
            int? accountId, int? categoryId, int? projectId,
            decimal? minAmount, decimal? maxAmount,
            string? searchText, string sortColumn, bool isAscending, DateTime? startDate = null, DateTime? endDate = null)
        {
            await InitAsync();

            var sql = @"
        WITH Perspectives AS (
            -- 1. Zwykłe Przychody (1) i Wydatki (0)
            SELECT 
                t.Id, t.Amount, t.Date, t.Description, t.Type, t.AccountId, 
                t.CategoryId, t.ProjectId, t.AccountId AS FilterAccountId,
                c.Name AS CategoryName, p.Name AS ProjectName, a.Name AS AccountName,
                CASE WHEN t.Type = 0 THEN -t.Amount ELSE t.Amount END AS SignedAmount,
                0 AS IsTransferIn,
                a.Currency AS AccountCurrency
            FROM ""Transaction"" t
            LEFT JOIN Category c ON t.CategoryId = c.Id
            LEFT JOIN Project p ON t.ProjectId = p.Id
            LEFT JOIN Account a ON t.AccountId = a.Id
            WHERE t.Type IN (0, 1)

            UNION ALL

            -- 2. Transfery WYCHODZĄCE (Perspektywa Konta Źródłowego)
            SELECT 
                t.Id, t.Amount, t.Date, t.Description, t.Type, t.AccountId, 
                t.CategoryId, t.ProjectId, t.AccountId AS FilterAccountId,
                c.Name AS CategoryName, p.Name AS ProjectName, a.Name AS AccountName,
                -t.Amount AS SignedAmount,
                0 AS IsTransferIn,
                a.Currency AS AccountCurrency
            FROM ""Transaction"" t
            LEFT JOIN Category c ON t.CategoryId = c.Id
            LEFT JOIN Project p ON t.ProjectId = p.Id
            LEFT JOIN Account a ON t.AccountId = a.Id
            WHERE t.Type = 2

            UNION ALL

                     -- 3. Transfery PRZYCHODZĄCE (Perspektywa Konta Docelowego + Kurs)
                SELECT
                    t.Id,
                    CASE
                        WHEN t.ExchangeRate IS NOT NULL AND t.ExchangeRate > 0
                            THEN ROUND(t.Amount * (1.0 / t.ExchangeRate), 2)
                        ELSE ROUND(t.Amount, 2)
                    END AS Amount,
                    t.Date, t.Description, t.Type, t.DestinationAccountId AS AccountId,
                    t.CategoryId, t.ProjectId, t.DestinationAccountId AS FilterAccountId,
                    c.Name AS CategoryName, p.Name AS ProjectName, aDest.Name AS AccountName,
                    CASE
                        WHEN t.ExchangeRate IS NOT NULL AND t.ExchangeRate > 0
                            THEN ROUND(t.Amount * (1.0 / t.ExchangeRate), 2)
                        ELSE ROUND(t.Amount, 2)
                    END AS SignedAmount,
                    1 AS IsTransferIn,
                    aDest.Currency AS AccountCurrency
                FROM ""Transaction"" t
                LEFT JOIN Category c ON t.CategoryId = c.Id
                LEFT JOIN Project p ON t.ProjectId = p.Id
                LEFT JOIN Account aDest ON t.DestinationAccountId = aDest.Id
                WHERE t.Type = 2 AND t.DestinationAccountId IS NOT NULL
        )
        SELECT 
            Id, Amount, Date, Description, Type, AccountId,CategoryId, ProjectId,
            IFNULL(CategoryName, '-') AS CategoryName,
            IFNULL(ProjectName, '-') AS ProjectName,
            IFNULL(AccountName, '-') AS AccountName,
            SignedAmount,
            IsTransferIn,
            AccountCurrency
        FROM Perspectives
        WHERE 1=1 ";

            var args = new List<object>();

            // Doklejanie filtrów (teraz kolumny FilterAccountId, CategoryId i ProjectId znów istnieją w CTE!)
            if (accountId.HasValue) { sql += " AND FilterAccountId = ? "; args.Add(accountId.Value); }
            if (categoryId.HasValue) { sql += " AND CategoryId = ? "; args.Add(categoryId.Value); }
            if (projectId.HasValue) { sql += " AND ProjectId = ? "; args.Add(projectId.Value); }
            if (minAmount.HasValue) { sql += " AND Amount >= ? "; args.Add(minAmount.Value); }
            if (maxAmount.HasValue) { sql += " AND Amount <= ? "; args.Add(maxAmount.Value); }
            if (startDate.HasValue) { sql += " AND Date >= ? "; args.Add(startDate.Value); }
            if (endDate.HasValue) { sql += " AND Date <= ? "; args.Add(endDate.Value); }

            if (!string.IsNullOrWhiteSpace(searchText))
            {
                sql += " AND (Description LIKE ? OR CategoryName LIKE ? OR ProjectName LIKE ?) ";
                var likeParam = $"%{searchText}%";
                args.AddRange(new object[] { likeParam, likeParam, likeParam });
            }

            string direction = isAscending ? "ASC" : "DESC";
            sql += sortColumn switch
            {
                "Date" => $" ORDER BY Date {direction}, Id {direction} ",
                "Account" => $" ORDER BY AccountName COLLATE NOCASE {direction} ",
                "Category" => $" ORDER BY CategoryName COLLATE NOCASE {direction} ",
                "Description" => $" ORDER BY Description COLLATE NOCASE {direction} ",
                "Project" => $" ORDER BY ProjectName COLLATE NOCASE {direction} ",
                "Amount" => $" ORDER BY SignedAmount {direction} ",
                _ => $" ORDER BY Date DESC, Id DESC "
            };

            return await _database.QueryAsync<TransactionDetailDto>(sql, args.ToArray());
        }

        // =================== Klasa pomocnicza =============================
        // Klasa używana wyłącznie wewnętrznie do rzutowania wyników zapytań agregujących SQL
        public class BalanceResult
        {
            public int AccountId { get; set; }
            public decimal Total { get; set; }
        }


        // ====================================================================
        // ==========  TRANSAKCJE CYKLICZNE (RECURRING TRANSACTIONS)  =========
        // ====================================================================

        public async Task<List<RecurringTransaction>> GetActiveRecurringTransactionsAsync()
        {
            await InitAsync();
            return await _database.Table<RecurringTransaction>()
                                  .Where(rt => rt.IsActive)
                                  .ToListAsync();
        }

        public async Task<List<RecurringTransaction>> GetRecurringTransactionsAsync()
        {
            await InitAsync();
            return await _database.Table<RecurringTransaction>().ToListAsync();
        }

        public async Task<int> DeleteRecurringTransactionAsync(RecurringTransaction recurringTransaction)
        {
            await InitAsync();
            return await _database.DeleteAsync(recurringTransaction);
        }

        public async Task<int> SaveRecurringTransactionAsync(RecurringTransaction recurringTransaction)
        {
            await InitAsync();
            if (recurringTransaction.Id != 0)
                return await _database.UpdateAsync(recurringTransaction);
            else
                return await _database.InsertAsync(recurringTransaction);
        }

        public async Task<RecurringTransaction?> GetRecurringTransactionAsync(int id)
        {
            await InitAsync();
            return await _database.Table<RecurringTransaction>().FirstOrDefaultAsync(r => r.Id == id);
        }

        // Metoda wyciągająca natywną transakcję SQLite do bezpiecznego wstrzykiwania wielu rekordów (Ochrona przed uszkodzeniem bazy)
        public async Task RunInTransactionAsync(Action<SQLite.SQLiteConnection> action)
        {
            await InitAsync();
            await _database.RunInTransactionAsync(action);
        }

        // ====================================================================
        //       OPERACJE DLA WYKRESÓW I RAPORTÓW (STATISTICS)
        // ====================================================================

        public async Task<List<CategoryExpenseSummaryDto>> GetCurrentMonthExpensesAsync()
        {
            await InitAsync();

            var startDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            var nextMonth = startDate.AddMonths(1);

            // Wyciągamy surowe dane. Waluty i tłumaczenia obsłuży logika biznesowa C#
            var sql = @"
                SELECT 
                    t.Amount, 
                    t.Date,
                    IFNULL(c.Name, '-') AS CategoryName,
                    IFNULL(c.ColorHex, '#9E9E9E') AS ColorHex,
                    a.Currency AS AccountCurrency
                FROM ""Transaction"" t
                LEFT JOIN Category c ON t.CategoryId = c.Id
                LEFT JOIN Account a ON t.AccountId = a.Id
                WHERE t.Type = 0 AND t.Date >= ? AND t.Date < ?";

            return await _database.QueryAsync<CategoryExpenseSummaryDto>(sql, startDate, nextMonth);
        }

        // ==========================================
        // OPERACJE DLA KATEGORII (CATEGORIES)
        // ==========================================

        public async Task<List<Category>> GetCategoriesAsync(bool includeArchived = false)
        {
            await InitAsync();
            var query = _database.Table<Category>();

            // Filtrujemy tylko aktywne, chyba że ktoś wyraźnie zażąda zarchiwizowanych
            if (!includeArchived)
            {
                query = query.Where(c => !c.IsArchived);
            }

            return await query.ToListAsync();
        }

        public async Task<int> SaveCategoryAsync(Category category)
        {
            await InitAsync();
            if (category.Id != 0) return await _database.UpdateAsync(category);
            else return await _database.InsertAsync(category);
        }

        public async Task<int> DeleteCategoryAsync(Category category)
        {
            await InitAsync();

            // 1. Oznaczamy główną kategorię jako usuniętą
            category.IsArchived = true;
            int result = await _database.UpdateAsync(category);

            // 2. Kaskadowe ukrywanie podkategorii (Integralność UX)
            var subCategories = await _database.Table<Category>().Where(c => c.ParentId == category.Id).ToListAsync();
            foreach (var sub in subCategories)
            {
                sub.IsArchived = true;
                await _database.UpdateAsync(sub);
            }

            return result;
        }

        // ==========================================
        // OPERACJE DLA PROJEKTÓW (PROJECTS)
        // ==========================================

        public async Task<List<Project>> GetProjectsAsync(bool includeArchived = false)
        {
            await InitAsync();
            var query = _database.Table<Project>();

            if (!includeArchived)
            {
                query = query.Where(p => !p.IsArchived);
            }

            return await query.ToListAsync();
        }

        public async Task<int> SaveProjectAsync(Project project)
        {
            await InitAsync();
            if (project.Id != 0) return await _database.UpdateAsync(project);
            else return await _database.InsertAsync(project);
        }

        public async Task<int> DeleteProjectAsync(Project project)
        {
            await InitAsync();
            project.IsArchived = true;
            int result = await _database.UpdateAsync(project);

            // Kaskadowe ukrywanie podprojektów
            var subProjects = await _database.Table<Project>().Where(p => p.ParentId == project.Id).ToListAsync();
            foreach (var sub in subProjects)
            {
                sub.IsArchived = true;
                await _database.UpdateAsync(sub);
            }

            return result;
        }

        //===================================================
        // --- ZARZĄDZANIE KURSAMI WALUT ---
        //===================================================

        public async Task<List<ExchangeRate>> GetExchangeRatesAsync()
        {
            await InitAsync();
            return await _database.Table<ExchangeRate>().OrderByDescending(e => e.Date).ToListAsync();
        }

        public async Task SaveExchangeRateAsync(ExchangeRate rate)
        {
            await InitAsync();
            if (rate.Id != 0)
                await _database.UpdateAsync(rate);
            else
                await _database.InsertAsync(rate);
        }

        public async Task DeleteExchangeRateAsync(ExchangeRate rate)
        {
            await InitAsync();
            await _database.DeleteAsync(rate);
        }

        // MAGIA: Inteligentne pobieranie kursu na konkretny dzień (lub ostatniego znanego)
        public async Task<decimal?> GetApplicableExchangeRateAsync(string sourceCurrency, string targetCurrency, DateTime transactionDate)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceCurrency);
            ArgumentException.ThrowIfNullOrWhiteSpace(targetCurrency);

            await InitAsync();

            sourceCurrency = sourceCurrency.Trim().ToUpperInvariant();
            targetCurrency = targetCurrency.Trim().ToUpperInvariant();

            if (sourceCurrency == targetCurrency)
                return 1m;

            var dayEndExclusive = transactionDate.Date.AddDays(1);

            var directRate = await _database.Table<ExchangeRate>()
                .Where(rate =>
                    rate.SourceCurrency == sourceCurrency &&
                    rate.TargetCurrency == targetCurrency &&
                    rate.Date < dayEndExclusive)
                .OrderByDescending(rate => rate.Date)
                .ThenByDescending(rate => rate.Id)
                .FirstOrDefaultAsync();

            var reverseRate = await _database.Table<ExchangeRate>()
                .Where(rate =>
                    rate.SourceCurrency == targetCurrency &&
                    rate.TargetCurrency == sourceCurrency &&
                    rate.Date < dayEndExclusive &&
                    rate.Rate > 0m)
                .OrderByDescending(rate => rate.Date)
                .ThenByDescending(rate => rate.Id)
                .FirstOrDefaultAsync();

            if (directRate is null && reverseRate is null)
                return null;

            if (directRate is not null &&
                (reverseRate is null || directRate.Date >= reverseRate.Date))
            {
                return directRate.Rate;
            }

            return 1m / reverseRate!.Rate;
        }

        public async Task<bool> ExchangeRateExistsAsync(string sourceCurrency, string targetCurrency, DateTime date, int excludeId = 0)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceCurrency);
            ArgumentException.ThrowIfNullOrWhiteSpace(targetCurrency);

            await InitAsync();

            sourceCurrency = sourceCurrency.Trim().ToUpperInvariant();
            targetCurrency = targetCurrency.Trim().ToUpperInvariant();

            var dayStart = date.Date;
            var dayEnd = dayStart.AddDays(1);

            var existingRate = await _database
                .Table<ExchangeRate>()
                .Where(x =>
                    x.Id != excludeId &&
                    x.SourceCurrency == sourceCurrency &&
                    x.TargetCurrency == targetCurrency &&
                    x.Date >= dayStart &&
                    x.Date < dayEnd)
                .FirstOrDefaultAsync();

            return existingRate is not null;
        }

        public async Task<int> SaveOrUpdateDailyExchangeRateAsync(string sourceCurrency, string targetCurrency, decimal rate, DateTime date)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceCurrency);
            ArgumentException.ThrowIfNullOrWhiteSpace(targetCurrency);

            if (rate <= 0)
                throw new ArgumentOutOfRangeException(nameof(rate), "Kurs musi być większy od zera.");

            await InitAsync();

            sourceCurrency = sourceCurrency.Trim().ToUpperInvariant();
            targetCurrency = targetCurrency.Trim().ToUpperInvariant();

            if (sourceCurrency == targetCurrency)
                throw new ArgumentException("Waluta źródłowa i docelowa muszą się różnić.");

            var dayStart = date.Date;
            var dayEnd = dayStart.AddDays(1);
            var result = 0;

            await _database.RunInTransactionAsync(connection =>
            {
                var existingRate = connection
                    .Table<ExchangeRate>()
                    .Where(x =>
                        x.SourceCurrency == sourceCurrency &&
                        x.TargetCurrency == targetCurrency &&
                        x.Date >= dayStart &&
                        x.Date < dayEnd)
                    .FirstOrDefault();

                if (existingRate is null)
                {
                    var newRate = new ExchangeRate
                    {
                        SourceCurrency = sourceCurrency,
                        TargetCurrency = targetCurrency,
                        Rate = rate,
                        Date = dayStart
                    };

                    result = connection.Insert(newRate);
                    return;
                }

                if (existingRate.Rate == rate)
                    return;

                existingRate.Rate = rate;
                existingRate.Date = dayStart;

                result = connection.Update(existingRate);
            });

            return result;
        }

        // ===================================================
        // --- RESETOWANIE BAZY DANYCH (FACTORY RESET) ---
        // ===================================================

        public async Task WipeAllDataAsync()
        {
            await InitAsync();

            // Kaskadowo usuwamy wszystko. Kolejność nie ma aż takiego znaczenia dla SQLite w trybie prostej bazy,
            // ale dobrą praktyką jest usuwanie najpierw dzieci (transakcji), potem rodziców (konta/kategorie).
            await _database.RunInTransactionAsync(conn =>
            {
                conn.DeleteAll<Transaction>();
                conn.DeleteAll<ExchangeRate>();
                conn.DeleteAll<Account>();
                conn.DeleteAll<Project>();
                conn.DeleteAll<Category>();
                conn.DeleteAll<RecurringTransaction>();
            });

            // Czyszczenie ustawień zapisanych w preferencjach (opcjonalnie, ale wskazane przy "Factory Reset")
            Preferences.Default.Remove("DefaultCurrency");
            Preferences.Default.Remove("FavoriteCurrencies");
            // Nie usuwamy wybranego języka i motywu, żeby aplikacja nie zgłupiała
        }

    }
}
