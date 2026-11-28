using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;
using System;
using System.IO;
using System.Net.Http;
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
        private static readonly string AdminChatId = Environment.GetEnvironmentVariable("TELEGRAM_CHAT_ID")
            ?? throw new InvalidOperationException("TELEGRAM_CHAT_ID не задана");

        private static readonly HttpClient _http = new HttpClient();
        private static bool _isRunning = false;

        static async Task Main()
        {
            _http.DefaultRequestHeaders.Add("User-Agent", "VelvetBot/1.0");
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
                    try { await bot.AnswerCallbackQueryAsync(update.CallbackQuery!.Id, cancellationToken: ct); }
                    catch { }
                    await HandleCallbackQuery(bot, update.CallbackQuery!, ct);
                    return;
                }

                if (update.Type != UpdateType.Message) return;
                var msg = update.Message!;
                if (msg.Type != MessageType.Text) return;

                var chatId = msg.Chat.Id;
                var text = msg.Text ?? "";

                if (chatId.ToString() != AdminChatId) return;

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
            if (chatId.ToString() != AdminChatId) return;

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
                "🤖 *Автоматизатор OGI VPN*\n\nНажмите кнопку, чтобы запустить.",
                parseMode: ParseMode.Markdown, replyMarkup: keyboard, cancellationToken: ct);
        }

        static async Task StartAutomation(ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            if (_isRunning)
            {
                await bot.SendTextMessageAsync(chatId, "⏳ Уже идёт процесс.", cancellationToken: ct);
                return;
            }

            _isRunning = true;
            int statusMsgId = 0;

            try
            {
                var statusMsg = await bot.SendTextMessageAsync(chatId, "🚀 Запуск...", cancellationToken: ct);
                statusMsgId = statusMsg.MessageId;
                await RunAutomationAsync(bot, chatId, statusMsgId, ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ {ex.Message}");
                if (statusMsgId != 0)
                {
                    try { await bot.EditMessageTextAsync(chatId, statusMsgId, $"❌ Ошибка: {ex.Message}", cancellationToken: ct); } catch { }
                }
            }
            finally
            {
                _isRunning = false;
                try { await ShowMainMenu(bot, chatId, ct); } catch { }
            }
        }

        static async Task EditStatus(ITelegramBotClient bot, long chatId, int messageId, string text, CancellationToken ct)
        {
            try { await bot.EditMessageTextAsync(chatId, messageId, text, cancellationToken: ct); } catch { }
        }

        static async Task RunAutomationAsync(ITelegramBotClient bot, long chatId, int statusMsgId, CancellationToken ct)
        {
            var tempMail = new TempMailPortalClient();

            // 1: TempMail
            await EditStatus(bot, chatId, statusMsgId, "📧 Создание почты...", ct);
            var (email, token) = await tempMail.CreateInboxAsync();
            Console.WriteLine($"Email: {email}");

            // 2: Chrome
            var options = new ChromeOptions();
            options.AddArgument("--headless=new");
            options.AddArgument("--no-sandbox");
            options.AddArgument("--disable-dev-shm-usage");
            options.AddArgument("--disable-gpu");
            options.AddArgument("--renderer-process-limit=1");
            options.AddArgument("--js-flags=--max-old-space-size=128");
            options.AddArgument("--disable-extensions");
            options.AddArgument("--disable-background-networking");
            options.AddArgument("--disable-default-apps");
            options.AddArgument("--no-first-run");
            options.AddArgument("--disable-blink-features=AutomationControlled");
            options.AddExcludedArgument("enable-automation");
            options.AddAdditionalOption("useAutomationExtension", false);
            options.AddArgument("--window-size=1920,1080");
            options.AddArgument("--user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/119.0.0.0 Safari/537.36");
            options.AddArgument("--remote-debugging-port=9222");
            options.AddArgument($"--user-data-dir=/tmp/chrome-profile-{Guid.NewGuid()}");
            options.AddArgument("--enable-features=Clipboard");

            var service = ChromeDriverService.CreateDefaultService();
            service.HideCommandPromptWindow = true;
            service.SuppressInitialDiagnosticInformation = true;

            using var driver = new ChromeDriver(service, options, TimeSpan.FromSeconds(60));
            var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(15));

            try
            {
                // 3: Login
                driver.Navigate().GoToUrl("https://1ogi.com/login");
                wait.Until(d => (bool)((IJavaScriptExecutor)d).ExecuteScript(
                    "return document.querySelector('#app') !== null && document.querySelector('#app').children.length > 0"
                ));
                await EditStatus(bot, chatId, statusMsgId, "📧 Ввод email...", ct);

                // 4: Email input
                var emailInput = wait.Until(d => (IWebElement)((IJavaScriptExecutor)d).ExecuteScript(@"
                    var inputs = document.querySelectorAll('input');
                    for (var i = 0; i < inputs.length; i++) {
                        if (inputs[i].type === 'email') return inputs[i];
                    }
                    return null;
                "));
                emailInput.SendKeys(email);

                // 5: Submit
                await EditStatus(bot, chatId, statusMsgId, "📤 Отправка...", ct);
                ((IJavaScriptExecutor)driver).ExecuteScript(@"
                    var buttons = document.querySelectorAll('button');
                    for (var i = 0; i < buttons.length; i++) {
                        var t = buttons[i].innerText.toLowerCase();
                        if (t.includes('отправить') || t.includes('next') || t.includes('продолжить') || t.includes('continue') || t.includes('send') || t.includes('code')) {
                            buttons[i].click(); return;
                        }
                    }
                    var forms = document.querySelectorAll('form');
                    if (forms.length > 0) forms[0].submit();
                ");

                // 6: Wait for OTP in TempMail
                await EditStatus(bot, chatId, statusMsgId, "🔑 Ожидание кода...", ct);
                string? otpCode = null;
                for (int attempt = 0; attempt < 30 && otpCode == null; attempt++)
                {
                    await Task.Delay(2000);
                    try
                    {
                        var messages = await tempMail.GetMessagesAsync(token);
                        if (messages.Count > 0)
                        {
                            var body = await tempMail.GetMessageContentAsync(token, messages[0].Id);
                            var matches = Regex.Matches(body, @"\b(\d{6})\b");
                            foreach (Match m in matches)
                            {
                                string candidate = m.Groups[1].Value;
                                if (candidate != "111111" && candidate != "000000" && candidate != "888888" && candidate != "555555" && candidate != "444444" && candidate != "333333")
                                {
                                    otpCode = candidate;
                                    break;
                                }
                            }
                        }
                    }
                    catch { }
                }

                if (string.IsNullOrEmpty(otpCode))
                    throw new Exception("OTP не получен");

                Console.WriteLine($"OTP: {otpCode}");

                // 7: Enter OTP + Login
                await EditStatus(bot, chatId, statusMsgId, "🔑 Ввод кода...", ct);
                wait.Until(d => (bool)((IJavaScriptExecutor)d).ExecuteScript(@"
                    var inputs = document.querySelectorAll('input');
                    for (var i = 0; i < inputs.length; i++) {
                        if (inputs[i].type !== 'email') return true;
                    }
                    return false;
                "));

                ((IJavaScriptExecutor)driver).ExecuteScript(@"
                    var inputs = document.querySelectorAll('input');
                    var codeInput = null;
                    for (var i = 0; i < inputs.length; i++) {
                        if (inputs[i].type !== 'email') { codeInput = inputs[i]; break; }
                    }
                    if (!codeInput) return false;
                    var setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
                    setter.call(codeInput, arguments[0]);
                    codeInput.dispatchEvent(new Event('input', { bubbles: true }));
                    codeInput.dispatchEvent(new Event('change', { bubbles: true }));
                    var buttons = document.querySelectorAll('button');
                    for (var i = 0; i < buttons.length; i++) {
                        var t = buttons[i].innerText.toLowerCase();
                        if (t.includes('войти') || t.includes('login') || t.includes('вход') || t.includes('sign in') || t.includes('подтвердить') || t.includes('confirm')) {
                            buttons[i].click(); return true;
                        }
                    }
                    return false;
                ", otpCode);

                // 8: Wait for dashboard
                wait.Until(d => (bool)((IJavaScriptExecutor)d).ExecuteScript(
                    "return document.body.innerText.includes('Настроить VPN')"
                ));
                await EditStatus(bot, chatId, statusMsgId, "⚙️ Настроить VPN...", ct);

                // 9: Click "Настроить VPN"
                ((IJavaScriptExecutor)driver).ExecuteScript(@"
                    var links = document.querySelectorAll('a');
                    for (var i = 0; i < links.length; i++) {
                        if (links[i].textContent.includes('Настроить VPN')) { links[i].click(); return; }
                    }
                ");

                // 10: Wait for /vpn/1, click "Начать настройку"
                wait.Until(d => d.Url.Contains("/vpn/1"));
                ((IJavaScriptExecutor)driver).ExecuteScript(@"
                    var buttons = document.querySelectorAll('button');
                    for (var i = 0; i < buttons.length; i++) {
                        if (buttons[i].textContent.trim() === 'Начать настройку') { buttons[i].click(); return; }
                    }
                ");

                // 11: Wait for /vpn/6, click "Получить ссылку"
                wait.Until(d => d.Url.Contains("/vpn/6"));
                wait.Until(d => (bool)((IJavaScriptExecutor)d).ExecuteScript(
                    "return document.body.innerText.includes('Получить ссылку')"
                ));
                ((IJavaScriptExecutor)driver).ExecuteScript(@"
                    var spans = document.querySelectorAll('span');
                    for (var i = 0; i < spans.length; i++) {
                        if (spans[i].textContent.includes('Получить ссылку')) {
                            var c = spans[i].closest('div.flex') || spans[i].parentElement;
                            c.click(); return;
                        }
                    }
                ");

                // 12: Extract sub.ogi-s.com link
                await EditStatus(bot, chatId, statusMsgId, "🔗 Получение ссылки...", ct);
                var finalLink = wait.Until(d => (string)((IJavaScriptExecutor)d).ExecuteScript(@"
                    var links = document.querySelectorAll('a');
                    for (var i = 0; i < links.length; i++) {
                        var href = links[i].href || '';
                        if (href.includes('sub.ogi-s.com')) return href;
                    }
                    var bodyText = document.body.innerText;
                    var match = bodyText.match(/https:\/\/sub\.ogi-s\.com\/sub\/[^\s]+/);
                    if (match) return match[0];
                    return null;
                "));

                if (string.IsNullOrEmpty(finalLink))
                    throw new Exception("Ссылка не найдена");

                finalLink = finalLink.Trim().TrimEnd('/', '"', '\'');
                Console.WriteLine($"✅ {finalLink}");

                // 13: Send to Telegram
                var happUrl = $"https://k.velvetvpn.xyz/keys/r?app=happ&k={Uri.EscapeDataString($"happ://add/{finalLink}")}";
                var incyUrl = $"https://k.velvetvpn.xyz/keys/r?app=incy&k={Uri.EscapeDataString($"incy://add/{finalLink}")}";

                var keyboard = new InlineKeyboardMarkup(new[]
                {
                    new[] { InlineKeyboardButton.WithUrl("📲 Импортировать в HAPP", happUrl) },
                    new[] { InlineKeyboardButton.WithUrl("📲 Импортировать в INCY", incyUrl) }
                });

                await bot.SendTextMessageAsync(chatId,
                    $"✅ *Готово!*\n\n🔗 `{finalLink}`\n\nНажмите кнопку ниже:",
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
