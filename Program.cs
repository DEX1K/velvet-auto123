using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace VelvetVpnAutomator
{
    class Program
    {
        private static readonly string BotToken = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN")
            ?? throw new InvalidOperationException("TELEGRAM_BOT_TOKEN не задана");

        // per-user: у каждого свой флаг, чтобы не блокировать друг друга
        private static readonly ConcurrentDictionary<long, bool> _runningUsers = new();
        private static readonly object _fileLock = new object();

        static async Task Main()
        {
            Console.OutputEncoding = Encoding.UTF8;

            var bot = new TelegramBotClient(BotToken);
            using var cts = new CancellationTokenSource();

            var receiverOptions = new ReceiverOptions { AllowedUpdates = Array.Empty<UpdateType>() };
            bot.StartReceiving(HandleUpdateAsync, HandleErrorAsync, receiverOptions, cancellationToken: cts.Token);

            try
            {
                var me = await bot.GetMeAsync();
                Console.WriteLine($"✅ Бот запущен: @{me.Username}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Ошибка: {ex.Message}");
                return;
            }

            await Task.Delay(-1, cts.Token);
        }

        static async Task HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken ct)
        {
            try
            {
                if (update.Type == UpdateType.CallbackQuery)
                {
                    try { await bot.AnswerCallbackQueryAsync(update.CallbackQuery!.Id, cancellationToken: ct); } catch { }
                    await HandleCallbackQuery(bot, update.CallbackQuery!, ct);
                    return;
                }

                if (update.Type != UpdateType.Message) return;
                var msg = update.Message!;
                if (msg.Type != MessageType.Text) return;

                var chatId = msg.Chat.Id;
                var text = msg.Text ?? "";

                if (text.StartsWith("/start")) { await ShowMainMenu(bot, chatId, ct); return; }
                if (text.StartsWith("/new")) { _ = Task.Run(() => StartAutomation(bot, chatId, ct)); return; }

                await ShowMainMenu(bot, chatId, ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ {ex.Message}");
            }
        }

        static async Task HandleCallbackQuery(ITelegramBotClient bot, CallbackQuery callback, CancellationToken ct)
        {
            var chatId = callback.Message!.Chat.Id;

            if (callback.Data == "new_account") { _ = Task.Run(() => StartAutomation(bot, chatId, ct)); return; }
            if (callback.Data == "main_menu") { await ShowMainMenu(bot, chatId, ct); return; }
        }

        static async Task ShowMainMenu(ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            var keyboard = new InlineKeyboardMarkup(new[]
            {
                new[] { InlineKeyboardButton.WithCallbackData("🚀 Создать новый аккаунт", "new_account") }
            });

            await bot.SendTextMessageAsync(chatId,
                "🤖 *Автоматизатор Velvet Proxy*\n\nНажмите кнопку, чтобы создать аккаунт и получить триал.",
                parseMode: ParseMode.Markdown, replyMarkup: keyboard, cancellationToken: ct);
        }

        static async Task StartAutomation(ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            // per-user блокировка
            if (!_runningUsers.TryAdd(chatId, true))
            {
                await bot.SendTextMessageAsync(chatId, "⏳ Уже идёт процесс, дождитесь завершения.", cancellationToken: ct);
                return;
            }

            int statusMsgId = 0;

            try
            {
                var statusMsg = await bot.SendTextMessageAsync(chatId, "🚀 Запуск...", cancellationToken: ct);
                statusMsgId = statusMsg.MessageId;
                await RunAutomationAsync(bot, chatId, statusMsgId, ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ [{chatId}] {ex.Message}");
                if (statusMsgId != 0)
                {
                    try { await bot.EditMessageTextAsync(chatId, statusMsgId, $"❌ Ошибка: {ex.Message}", cancellationToken: ct); } catch { }
                }
            }
            finally
            {
                _runningUsers.TryRemove(chatId, out _);
                try { await ShowMainMenu(bot, chatId, ct); } catch { }
            }
        }

        static async Task EditStatus(ITelegramBotClient bot, long chatId, int messageId, string text, CancellationToken ct)
        {
            try { await bot.EditMessageTextAsync(chatId, messageId, text, cancellationToken: ct); } catch { }
        }

        static async Task RunAutomationAsync(ITelegramBotClient bot, long chatId, int statusMsgId, CancellationToken ct)
        {
            // 1: TempMail
            await EditStatus(bot, chatId, statusMsgId, "📧 Создание временной почты...", ct);
            var tempMail = new TempMailPortalClient();
            var (email, token) = await tempMail.CreateInboxAsync();
            Console.WriteLine($"[{chatId}] Email: {email}");

            // 2: Chrome
            await EditStatus(bot, chatId, statusMsgId, "🌐 Запуск браузера...", ct);
            var options = new ChromeOptions();
            options.AddArgument("--headless=new");
            options.AddArgument("--disable-gpu");
            options.AddArgument("--no-sandbox");
            options.AddArgument("--disable-dev-shm-usage");
            options.AddArgument("--disable-blink-features=AutomationControlled");
            options.AddExcludedArgument("enable-automation");
            options.AddAdditionalOption("useAutomationExtension", false);
            options.AddArgument("--window-size=1920,1080");
            options.AddArgument("--user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            options.AddArgument($"--user-data-dir=/tmp/chrome-profile-{Guid.NewGuid()}");

            var service = ChromeDriverService.CreateDefaultService();
            service.HideCommandPromptWindow = true;
            service.SuppressInitialDiagnosticInformation = true;

            using var driver = new ChromeDriver(service, options, TimeSpan.FromSeconds(60));
            var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(30));

            try
            {
                // 3: Load
                await EditStatus(bot, chatId, statusMsgId, "🔐 Загрузка страницы...", ct);
                driver.Navigate().GoToUrl("https://velvetproxy.app/auth/email");
                wait.Until(d => d.FindElement(By.CssSelector("input[type='email']")));

                // 4: Enter email
                await EditStatus(bot, chatId, statusMsgId, "📧 Ввод email...", ct);
                var emailInput = driver.FindElement(By.CssSelector("input[type='email']"));
                emailInput.Clear();
                emailInput.SendKeys(email);

                // 5: Checkboxes
                await EditStatus(bot, chatId, statusMsgId, "☑️ Отметка галочек...", ct);
                try
                {
                    var checkboxes = wait.Until(d => d.FindElements(By.XPath("//input[@type='checkbox']")));
                    if (checkboxes.Count >= 2)
                    {
                        if (!checkboxes[0].Selected)
                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", checkboxes[0]);

                        bool consentChecked = false;
                        for (int attempt = 0; attempt < 5; attempt++)
                        {
                            try
                            {
                                ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", checkboxes[1]);
                                Thread.Sleep(150);
                                bool isChecked = (bool)((IJavaScriptExecutor)driver).ExecuteScript("return arguments[0].checked;", checkboxes[1]);
                                if (isChecked) { consentChecked = true; break; }
                            }
                            catch { Thread.Sleep(200); }
                        }

                        if (!consentChecked)
                        {
                            try
                            {
                                var label = driver.FindElement(By.XPath("//label[contains(text(),'согласие')]"));
                                ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", label);
                                Thread.Sleep(150);
                                bool isChecked = (bool)((IJavaScriptExecutor)driver).ExecuteScript("return arguments[0].checked;", checkboxes[1]);
                                if (isChecked) consentChecked = true;
                            }
                            catch { }
                        }

                        if (!consentChecked)
                        {
                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].checked = true;", checkboxes[1]);
                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].dispatchEvent(new Event('change', { bubbles: true }));", checkboxes[1]);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[{chatId}] Checkbox warning: {ex.Message}");
                }

                // 6: Submit
                await EditStatus(bot, chatId, statusMsgId, "📤 Отправка формы...", ct);
                Thread.Sleep(1000);
                emailInput.SendKeys(Keys.Enter);

                // 7: Wait /auth/email-confirm
                await EditStatus(bot, chatId, statusMsgId, "⏳ Ожидание перехода...", ct);
                bool onConfirmPage = false;
                int attempts = 0;

                while (!onConfirmPage && attempts < 10)
                {
                    Thread.Sleep(1500);

                    if (driver.Url.Contains("/auth/email-confirm"))
                    {
                        onConfirmPage = true;
                        break;
                    }

                    for (int i = 0; i < 3; i++)
                    {
                        driver.Navigate().Refresh();
                        Thread.Sleep(800);
                    }

                    if (driver.Url.Contains("/auth/email-confirm"))
                    {
                        onConfirmPage = true;
                        break;
                    }

                    attempts++;
                    driver.Navigate().GoToUrl("https://velvetproxy.app/auth/email");
                    Thread.Sleep(1500);

                    var newEmailInput = driver.FindElement(By.CssSelector("input[type='email']"));
                    newEmailInput.Clear();
                    newEmailInput.SendKeys(email);

                    try
                    {
                        var checkboxes = driver.FindElements(By.XPath("//input[@type='checkbox']"));
                        if (checkboxes.Count >= 2)
                        {
                            if (!checkboxes[0].Selected) ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", checkboxes[0]);
                            bool consentChecked = false;
                            for (int j = 0; j < 5; j++)
                            {
                                try
                                {
                                    ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", checkboxes[1]);
                                    Thread.Sleep(150);
                                    bool isChecked = (bool)((IJavaScriptExecutor)driver).ExecuteScript("return arguments[0].checked;", checkboxes[1]);
                                    if (isChecked) { consentChecked = true; break; }
                                }
                                catch { Thread.Sleep(200); }
                            }
                            if (!consentChecked)
                            {
                                ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].checked = true;", checkboxes[1]);
                                ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].dispatchEvent(new Event('change', { bubbles: true }));", checkboxes[1]);
                            }
                        }
                    }
                    catch { }

                    Thread.Sleep(800);
                    newEmailInput.SendKeys(Keys.Enter);
                }

                if (!onConfirmPage)
                    throw new Exception("Не удалось перейти на /auth/email-confirm");

                // 8: Find OTP field
                await EditStatus(bot, chatId, statusMsgId, "🔑 Поиск поля OTP...", ct);
                IWebElement? otpInput = null;
                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(500);
                    try
                    {
                        var allInputs = driver.FindElements(By.CssSelector("input"));
                        foreach (var inp in allInputs)
                        {
                            var type = inp.GetAttribute("type") ?? "";
                            if (inp.Displayed &&
                                type != "email" && type != "checkbox" &&
                                type != "hidden" && type != "submit" && type != "button")
                            {
                                otpInput = inp;
                                break;
                            }
                        }
                        if (otpInput != null) break;
                    }
                    catch { }
                }
                if (otpInput == null) throw new Exception("Поле OTP не найдено");

                // 9: Get OTP
                await EditStatus(bot, chatId, statusMsgId, "📬 Получение OTP...", ct);
                string? otp = null;
                for (int attempt = 0; attempt < 30; attempt++)
                {
                    await Task.Delay(1500, ct);
                    var messages = await tempMail.GetMessagesAsync(token);
                    if (messages.Count > 0)
                    {
                        var body = await tempMail.GetMessageContentAsync(token, messages[0].Id);
                        var cleaned = body.Replace("\n", " ").Replace("\r", " ").Replace("\t", " ");
                        var matches = Regex.Matches(cleaned, @"\b(\d{6})\b");
                        foreach (Match m in matches)
                        {
                            string candidate = m.Groups[1].Value;
                            if (candidate != "180831" && candidate != "000000" &&
                                candidate != "111111" && candidate != "888888")
                            {
                                otp = candidate;
                                break;
                            }
                        }
                        if (!string.IsNullOrEmpty(otp)) break;
                    }
                }
                if (string.IsNullOrEmpty(otp)) throw new Exception("OTP не получен");

                // 10: Enter OTP
                await EditStatus(bot, chatId, statusMsgId, "🔑 Ввод OTP...", ct);
                otpInput.SendKeys(otp);

                IWebElement? confirmBtn = null;
                for (int i = 0; i < 5; i++)
                {
                    try { confirmBtn = driver.FindElement(By.XPath("//button[contains(text(),'Подтвердить')]")); break; }
                    catch { Thread.Sleep(300); }
                }
                if (confirmBtn != null) ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", confirmBtn);
                Thread.Sleep(2000);

                // 11: Trial
                await EditStatus(bot, chatId, statusMsgId, "🎁 Активация триала...", ct);
                try { driver.Manage().Window.Maximize(); } catch { }
                if (driver.Url.Contains("/lk/welcome"))
                {
                    bool trialActivated = false;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            Thread.Sleep(500);
                            wait.Until(d => ((IJavaScriptExecutor)d).ExecuteScript("return document.readyState").ToString() == "complete");
                            Thread.Sleep(1000);

                            var trialBtn = wait.Until(d => d.FindElement(By.XPath("//span[text()='Начать пробную подписку']/..")));
                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", trialBtn);

                            try
                            {
                                var shortWait = new WebDriverWait(driver, TimeSpan.FromSeconds(3));
                                shortWait.Until(d => d.Url.Contains("/lk/list"));
                                trialActivated = true;
                                break;
                            }
                            catch (WebDriverTimeoutException)
                            {
                                if (!driver.Url.Contains("/lk/welcome"))
                                {
                                    driver.Navigate().GoToUrl("https://velvetproxy.app/lk/welcome");
                                    Thread.Sleep(1000);
                                }
                                else
                                {
                                    driver.Navigate().Refresh();
                                    Thread.Sleep(1000);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[{chatId}] Trial warning: {ex.Message}");
                            driver.Navigate().Refresh();
                            Thread.Sleep(1000);
                        }
                    }

                    if (!trialActivated)
                    {
                        driver.Navigate().GoToUrl("https://velvetproxy.app/lk/list");
                        Thread.Sleep(1000);
                    }
                }

                // 12: Go to subscriptions
                await EditStatus(bot, chatId, statusMsgId, "📋 Переход к подпискам...", ct);
                driver.Navigate().GoToUrl("https://velvetproxy.app/lk/list");
                Thread.Sleep(800);

                var subscriptionLink = wait.Until(d => d.FindElement(By.XPath("//a[contains(@class, 'NavListItem-module__root')]")));
                ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", subscriptionLink);
                Thread.Sleep(800);

                // 13: Get final link
                await EditStatus(bot, chatId, statusMsgId, "🔗 Получение ссылки...", ct);
                try { driver.Manage().Window.Maximize(); } catch { }
                var setupLink = wait.Until(d => d.FindElement(By.XPath("//a[contains(@class, 'Button-module__root') and .//span[text()='Установка и настройка']]")));
                string finalLink = setupLink.GetAttribute("href");

                if (string.IsNullOrEmpty(finalLink))
                    throw new Exception("Ссылка не найдена");

                Console.WriteLine($"[{chatId}] ✅ {finalLink}");

                // Save to file (with lock)
                try
                {
                    lock (_fileLock)
                    {
                        File.AppendAllText("accounts.txt", $"{email}:{finalLink}\n");
                    }
                }
                catch { }

                // 14: Send result with HAPP/INCY buttons (домен velvetproxy.app)
                var happUrl = $"https://k.velvetproxy.app/keys/r?app=happ&k={Uri.EscapeDataString($"happ://add/{finalLink}")}";
                var incyUrl = $"https://k.velvetproxy.app/keys/r?app=incy&k={Uri.EscapeDataString($"incy://add/{finalLink}")}";

                var keyboard = new InlineKeyboardMarkup(new[]
                {
                    new[] { InlineKeyboardButton.WithUrl("📲 Импортировать в HAPP", happUrl) },
                    new[] { InlineKeyboardButton.WithUrl("📲 Импортировать в INCY", incyUrl) },
                    new[] { InlineKeyboardButton.WithUrl("🌐 Открыть ссылку", finalLink) }
                });

                await bot.SendTextMessageAsync(chatId,
                    $"✅ *Готово!*\n\n📧 `{email}`\n🔗 `{finalLink}`\n\nНажмите кнопку ниже для импорта:",
                    parseMode: ParseMode.Markdown, replyMarkup: keyboard, cancellationToken: ct);

                try { await bot.DeleteMessageAsync(chatId, statusMsgId, cancellationToken: ct); } catch { }
            }
            finally
            {
                try { driver.Quit(); } catch { }
            }
        }

        static Task HandleErrorAsync(ITelegramBotClient bot, Exception exception, CancellationToken ct)
        {
            Console.WriteLine($"❌ {exception.Message}");
            return Task.CompletedTask;
        }
    }

    public class TempMailPortalClient
    {
        private readonly HttpClient _http = new HttpClient();
        private const string BaseUrl = "https://api.tempmailportal.com/api";

        public TempMailPortalClient() => _http.DefaultRequestHeaders.Add("User-Agent", "Dalboebov/1.0");

        public async Task<(string email, string token)> CreateInboxAsync()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    var resp = await _http.PostAsync($"{BaseUrl}/inbox", null);
                    if (!resp.IsSuccessStatusCode) { await Task.Delay(1000); continue; }

                    var json = await resp.Content.ReadAsStringAsync();
                    if (!json.TrimStart().StartsWith("{")) { await Task.Delay(1000); continue; }

                    using var doc = JsonDocument.Parse(json);
                    var address = doc.RootElement.GetProperty("address").GetString() ?? throw new Exception("Нет адреса");
                    var token = doc.RootElement.GetProperty("token").GetString() ?? throw new Exception("Нет токена");
                    return (address, token);
                }
                catch { await Task.Delay(1000); }
            }
            throw new Exception("Не удалось создать почту");
        }

        public async Task<List<TempMailMessage>> GetMessagesAsync(string token)
        {
            try
            {
                _http.DefaultRequestHeaders.Authorization = new("Bearer", token);
                var resp = await _http.GetAsync($"{BaseUrl}/messages");
                if (!resp.IsSuccessStatusCode) return new List<TempMailMessage>();

                var json = await resp.Content.ReadAsStringAsync();
                if (!json.TrimStart().StartsWith("[")) return new List<TempMailMessage>();

                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.EnumerateArray().Select(m => new TempMailMessage
                {
                    Id = m.GetProperty("id").GetString() ?? "",
                    From = m.TryGetProperty("from", out var f) ? f.GetString() ?? "" : ""
                }).ToList();
            }
            catch { return new List<TempMailMessage>(); }
        }

        public async Task<string> GetMessageContentAsync(string token, string messageId)
        {
            try
            {
                _http.DefaultRequestHeaders.Authorization = new("Bearer", token);
                var resp = await _http.GetAsync($"{BaseUrl}/messages/{messageId}");
                if (!resp.IsSuccessStatusCode) return "";

                var json = await resp.Content.ReadAsStringAsync();
                if (!json.TrimStart().StartsWith("{")) return "";

                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("html", out var h) ? h.GetString() ?? "" :
                       doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            }
            catch { return ""; }
        }
    }

    public class TempMailMessage
    {
        public string Id { get; set; } = "";
        public string From { get; set; } = "";
    }
}
