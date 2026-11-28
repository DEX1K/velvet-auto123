using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;
using OpenQA.Selenium.Interactions;
using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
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
            ?? throw new InvalidOperationException("Переменная TELEGRAM_BOT_TOKEN не задана");

        private static readonly HttpClient _http = new HttpClient();
        
        // Блокировка запуска для каждого пользователя отдельно
        private static readonly ConcurrentDictionary<long, bool> _runningUsers = new();
        
        // Хранилища для капчи (у каждого пользователя свои)
        private static readonly ConcurrentDictionary<long, string> _captchaAnswers = new();
        private static readonly ConcurrentDictionary<long, bool> _captchaWaiting = new();

        static async Task Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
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
                Console.WriteLine($"❌ Ошибка авторизации: {ex.Message}");
                return;
            }

            Console.WriteLine("Бот работает.");
            await Task.Delay(-1, cts.Token);
        }

        // ================= TELEGRAM =================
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

                Console.WriteLine($"[СООБЩЕНИЕ] chatId={chatId}, text='{text}', ожидание_капчи={_captchaWaiting.ContainsKey(chatId)}");
                Console.Out.Flush();

                // Логика ввода капчи для конкретного пользователя
                if (_captchaWaiting.ContainsKey(chatId) && _captchaWaiting[chatId])
                {
                    try { await bot.DeleteMessageAsync(chatId, msg.MessageId, cancellationToken: ct); } catch { }

                    Console.WriteLine($"[КАПЧА] ПРИНЯТ ответ от {chatId}: '{text.Trim()}'");
                    Console.Out.Flush();
                    
                    _captchaAnswers[chatId] = text.Trim();
                    
                    var confirmMsg = await bot.SendTextMessageAsync(chatId, $"✅ Принято: {text.Trim()}", cancellationToken: ct);
                    await Task.Delay(1000, ct);
                    try { await bot.DeleteMessageAsync(chatId, confirmMsg.MessageId, cancellationToken: ct); } catch { }
                    return;
                }

                if (text.StartsWith("/start")) { await ShowMainMenu(bot, chatId, ct); return; }
                if (text.StartsWith("/new")) { _ = Task.Run(() => StartAutomation(bot, chatId, ct)); return; }

                await ShowMainMenu(bot, chatId, ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Ошибка в HandleUpdateAsync: {ex.Message}");
            }
        }

        static async Task HandleCallbackQuery(ITelegramBotClient bot, CallbackQuery callback, CancellationToken ct)
        {
            var chatId = callback.Message!.Chat.Id;
            var data = callback.Data ?? "";

            if (data == "new_account") { _ = Task.Run(() => StartAutomation(bot, chatId, ct)); return; }

            if (data == "no_captcha")
            {
                Console.WriteLine($"[КАПЧА] Пользователь {chatId} нажал 'Капчи нет' — пропускаем.");
                _captchaAnswers[chatId] = "__SKIP__";
                try { await bot.SendTextMessageAsync(chatId, "⏭ Пропускаю капчу.", cancellationToken: ct); } catch { }
                return;
            }

            if (data == "main_menu") { await ShowMainMenu(bot, chatId, ct); return; }
        }

        static async Task ShowMainMenu(ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            var keyboard = new InlineKeyboardMarkup(new[]
            {
                new[] { InlineKeyboardButton.WithCallbackData("🚀 Создать новый аккаунт", "new_account") }
            });

            await bot.SendTextMessageAsync(chatId,
                "🤖 *Автоматизатор Velvet Proxy*\n\nНажмите кнопку, чтобы запустить.",
                parseMode: ParseMode.Markdown, replyMarkup: keyboard, cancellationToken: ct);
        }

        static async Task StartAutomation(ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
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
                Console.WriteLine($"❌ Ошибка автоматизации у {chatId}: {ex.Message}");
                Console.Out.Flush();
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

        // ================= ОСНОВНАЯ ЛОГИКА =================
        static async Task RunAutomationAsync(ITelegramBotClient bot, long chatId, int statusMsgId, CancellationToken ct)
        {
            // ИСПОЛЬЗУЕМ TMAILOR
            var tempMail = new TmailorClient();

            await EditStatus(bot, chatId, statusMsgId, "📧 [1] Создание почты...", ct);
            var (email, token) = await tempMail.CreateInboxAsync();
            Console.WriteLine($"[{chatId}] Email: {email}");
            Console.Out.Flush();

            await EditStatus(bot, chatId, statusMsgId, "🌐 [2] Запуск браузера...", ct);

            var options = new ChromeOptions();
            options.AddArgument("--headless=new");
            options.AddArgument("--no-sandbox");
            options.AddArgument("--disable-setuid-sandbox");
            options.AddArgument("--disable-dev-shm-usage");
            options.AddArgument("--disable-gpu");
            options.AddArgument("--renderer-process-limit=1");
            options.AddArgument("--js-flags=--max-old-space-size=128");
            options.AddArgument("--disable-extensions");
            options.AddArgument("--disable-background-networking");
            options.AddArgument("--disable-default-apps");
            options.AddArgument("--disable-sync");
            options.AddArgument("--disable-translate");
            options.AddArgument("--hide-scrollbars");
            options.AddArgument("--mute-audio");
            options.AddArgument("--no-first-run");
            options.AddArgument("--ignore-certificate-errors");
            options.AddArgument("--disable-blink-features=AutomationControlled");
            options.AddExcludedArgument("enable-automation");
            options.AddAdditionalOption("useAutomationExtension", false);
            options.AddArgument("--window-size=1920,1080");
            options.AddArgument("--user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/119.0.0.0 Safari/537.36");
            options.AddArgument("--remote-debugging-port=9222");
            options.AddArgument($"--user-data-dir=/tmp/chrome-profile-{Guid.NewGuid()}");
            options.AddArgument("--lang=ru-RU");
            options.AddArgument("--accept-lang=ru-RU,ru");
            options.AddUserProfilePreference("intl.accept_languages", "ru-RU,ru");

            var service = ChromeDriverService.CreateDefaultService();
            service.HideCommandPromptWindow = true;
            service.SuppressInitialDiagnosticInformation = true;

            using var driver = new ChromeDriver(service, options, TimeSpan.FromSeconds(60));
            var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(30));

            try
            {
                // ======== ШАГ 1. ОТКРЫТИЕ ========
                await EditStatus(bot, chatId, statusMsgId, "📝 [3] Открытие страницы...", ct);
                driver.Navigate().GoToUrl("https://velvetproxy.app/auth/email");
                wait.Until(d => d.FindElement(By.CssSelector("input[type='email']")));
                Thread.Sleep(1000);

                // ======== ШАГ 2. КАПЧА (СНАЧАЛА) ========
                await EditStatus(bot, chatId, statusMsgId, "🖼 [4] Решение капчи...", ct);
                await SolveCaptchaIfPresent(bot, chatId, driver, ct);

                // ======== ШАГ 3. EMAIL + ГАЛОЧКИ ========
                await EditStatus(bot, chatId, statusMsgId, "📧 [5] Заполнение формы...", ct);

                Console.WriteLine($"[{chatId}] [ФОРМА] Ввод email...");
                var emailInput = driver.FindElement(By.CssSelector("input[type='email']"));
                emailInput.Clear();
                emailInput.SendKeys(email);

                Console.WriteLine($"[{chatId}] [ФОРМА] Отметка галочек...");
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
                                Thread.Sleep(100);
                                bool isChecked = (bool)((IJavaScriptExecutor)driver).ExecuteScript("return arguments[0].checked;", checkboxes[1]);
                                if (isChecked) { consentChecked = true; break; }
                            }
                            catch { Thread.Sleep(100); }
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
                    Console.WriteLine($"[{chatId}] [ФОРМА] Ошибка галочек: {ex.Message}");
                }

                // ======== ШАГ 4. ОТПРАВКА ФОРМЫ ЧЕРЕЗ ENTER ========
                await EditStatus(bot, chatId, statusMsgId, "📤 [6] Отправка формы...", ct);
                Thread.Sleep(500);
                emailInput.SendKeys(Keys.Enter);

                // ======== ШАГ 5. ОЖИДАНИЕ /auth/email-confirm ========
                Console.WriteLine($"[{chatId}] Ожидание /auth/email-confirm...");
                Console.Out.Flush();
                bool onConfirmPage = false;
                for (int attempt = 0; attempt < 15; attempt++)
                {
                    Thread.Sleep(800);

                    if (driver.Url.Contains("/auth/email-confirm"))
                    {
                        onConfirmPage = true;
                        break;
                    }

                    if (CaptchaPresent(driver))
                    {
                        Console.WriteLine($"[{chatId}] Капча появилась. Решаем...");
                        await SolveCaptchaIfPresent(bot, chatId, driver, ct);
                        emailInput.SendKeys(Keys.Enter);
                    }
                }

                if (!onConfirmPage)
                    throw new Exception($"Не перешли на /auth/email-confirm. URL: {driver.Url}");

                // ======== ШАГ 6. OTP ========
                await EditStatus(bot, chatId, statusMsgId, "🔑 [7] Ожидание OTP...", ct);

                bool otpFieldFound = false;
                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(300);
                    try
                    {
                        var el = driver.FindElement(By.CssSelector("input[class*='input'], input[class*='field']"));
                        if (el.Displayed && el.GetAttribute("type") != "email")
                        {
                            otpFieldFound = true;
                            break;
                        }
                    }
                    catch { }
                }
                if (!otpFieldFound) throw new Exception("Поле OTP не найдено");

                string? otp = null;
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    Thread.Sleep(500); // Tmailor может тупить, ждем полсекунды
                    var messages = await tempMail.GetMessagesAsync(token);
                    if (messages.Count > 0)
                    {
                        var body = await tempMail.GetMessageContentAsync(token, messages[0].Id);
                        var cleaned = body.Replace("\n", " ").Replace("\r", " ").Replace("\t", " ");
                        var matches = Regex.Matches(cleaned, @"\b(\d{6})\b");
                        foreach (Match m in matches)
                        {
                            string candidate = m.Groups[1].Value;
                            if (candidate != "180831" && candidate != "000000") { otp = candidate; break; }
                        }
                        if (!string.IsNullOrEmpty(otp)) break;
                    }
                }
                if (string.IsNullOrEmpty(otp)) throw new Exception("OTP не получен");
                Console.WriteLine($"[{chatId}] OTP: {otp}");
                Console.Out.Flush();

                IWebElement? otpInput = null;
                for (int i = 0; i < 10; i++)
                {
                    try
                    {
                        otpInput = driver.FindElement(By.CssSelector("input[class*='input'], input[class*='field']"));
                        if (otpInput.Displayed && otpInput.GetAttribute("type") != "email") break;
                    }
                    catch { }
                    Thread.Sleep(300);
                }
                if (otpInput == null) throw new Exception("Поле OTP не найдено после получения кода");

                try
                {
                    ((IJavaScriptExecutor)driver).ExecuteScript(@"
                        const code = arguments[0];
                        const inputs = document.querySelectorAll('input');
                        for (const inp of inputs) {
                            if (inp.type === 'email') continue;
                            if (inp.type === 'text' || inp.type === 'tel' || inp.type === 'number' || !inp.type) {
                                const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
                                setter.call(inp, code);
                                inp.dispatchEvent(new Event('input', { bubbles: true }));
                                inp.dispatchEvent(new Event('change', { bubbles: true }));
                                inp.focus();
                                return true;
                            }
                        }
                        return false;
                    ", otp);
                    Console.WriteLine($"[{chatId}] [OTP] Введён через JS.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[{chatId}] [OTP] JS-ввод не сработал: {ex.Message}, пробуем SendKeys.");
                    try { otpInput.Clear(); otpInput.SendKeys(otp); } catch { }
                }

                Thread.Sleep(400);

                bool submitted = false;
                var submitSelectors = new[]
                {
                    "//button[contains(., 'Подтвердить')]",
                    "//button[contains(., 'Next')]",
                    "//button[contains(., 'Продолжить')]",
                    "//button[contains(., 'Continue')]",
                    "//button[@type='submit']"
                };

                foreach (var sel in submitSelectors)
                {
                    try
                    {
                        var btns = driver.FindElements(By.XPath(sel));
                        foreach (var b in btns)
                        {
                            if (b.Displayed && b.Enabled)
                            {
                                ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].scrollIntoView({block:'center'});", b);
                                Thread.Sleep(200);
                                try { b.Click(); } catch { ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", b); }
                                Console.WriteLine($"[{chatId}] [OTP] ✅ Нажата кнопка: '{b.Text}'");
                                submitted = true;
                                break;
                            }
                        }
                        if (submitted) break;
                    }
                    catch { }
                }

                if (!submitted)
                {
                    Console.WriteLine($"[{chatId}] [OTP] Кнопка не найдена, Enter.");
                    try { otpInput.SendKeys(Keys.Enter); } catch { }
                }
                Thread.Sleep(1500);

                // ======== ШАГ 7. ТРИАЛ ========
                await EditStatus(bot, chatId, statusMsgId, "🎁 [8] Активация триала...", ct);
                Console.WriteLine($"[{chatId}] URL после OTP: {driver.Url}");
                Console.Out.Flush();

                if (driver.Url.Contains("/lk/welcome"))
                {
                    bool trialActivated = false;

                    for (int attempt = 0; attempt < 5 && !trialActivated; attempt++)
                    {
                        try
                        {
                            Thread.Sleep(1000);

                            if (CaptchaPresent(driver))
                            {
                                Console.WriteLine($"[{chatId}] [ТРИАЛ] На /lk/welcome обнаружена капча! Решаем...");
                                Console.Out.Flush();
                                await SolveCaptchaIfPresent(bot, chatId, driver, ct);
                                Thread.Sleep(1000);
                            }

                            IWebElement? trialBtn = null;
                            var trialSelectors = new[]
                            {
                                "//button[contains(., 'Start a trial subscription')]",
                                "//button[contains(., 'Start trial subscription')]",
                                "//button[contains(., 'Start a trial')]",
                                "//button[contains(., 'Start trial')]",
                                "//button[contains(., 'trial subscription')]",
                                "//button[contains(., 'Начать пробную подписку')]",
                                "//button[contains(., 'Начать пробную')]",
                                "//button[contains(., 'Попробовать')]",
                                "//span[contains(text(), 'Start a trial')]/..",
                                "//span[contains(text(), 'trial subscription')]/..",
                                "//span[contains(text(), 'Начать пробную')]/.."
                            };

                            foreach (var sel in trialSelectors)
                            {
                                try
                                {
                                    var btns = driver.FindElements(By.XPath(sel));
                                    foreach (var b in btns)
                                    {
                                        if (b.Displayed && b.Enabled)
                                        {
                                            trialBtn = b;
                                            Console.WriteLine($"[{chatId}] [ТРИАЛ] Кнопка найдена по селектору: {sel}");
                                            break;
                                        }
                                    }
                                    if (trialBtn != null) break;
                                }
                                catch { }
                            }

                            if (trialBtn == null)
                            {
                                Console.WriteLine($"[{chatId}] [ТРИАЛ] Кнопка не найдена — вероятно, триал уже активирован. Переходим на /lk/list...");
                                trialActivated = true;
                                break;
                            }

                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].scrollIntoView({block:'center'});", trialBtn);
                            Thread.Sleep(300);
                            try { trialBtn.Click(); }
                            catch { ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", trialBtn); }
                            Console.WriteLine($"[{chatId}] [ТРИАЛ] Кнопка нажата (попытка {attempt + 1})");

                            Thread.Sleep(4000);

                            if (CaptchaPresent(driver))
                            {
                                Console.WriteLine($"[{chatId}] [ТРИАЛ] Появилась капча после клика! Решаем...");
                                await SolveCaptchaIfPresent(bot, chatId, driver, ct);
                                Thread.Sleep(1500);
                            }

                            Console.WriteLine($"[{chatId}] [ТРИАЛ] URL после клика: {driver.Url}");
                            Console.Out.Flush();

                            if (driver.Url.Contains("/lk/list") || !driver.Url.Contains("/lk/welcome"))
                            {
                                trialActivated = true;
                                Console.WriteLine($"[{chatId}] [ТРИАЛ] ✅ Переход на /lk/list");
                                break;
                            }

                            var stillThere = driver.FindElements(By.XPath("//span[contains(text(), 'Начать пробную')]/..")).Any(e => e.Displayed);
                            if (!stillThere)
                            {
                                Console.WriteLine($"[{chatId}] [ТРИАЛ] Кнопка исчезла — триал активирован, переходим на /lk/list");
                                trialActivated = true;
                                break;
                            }

                            Console.WriteLine($"[{chatId}] [ТРИАЛ] Кнопка ещё на месте — повторяем.");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[{chatId}] [ТРИАЛ] Ошибка попытки {attempt + 1}: {ex.Message}");
                            Thread.Sleep(1000);
                        }
                    }

                    if (!trialActivated)
                        Console.WriteLine($"[{chatId}] [ТРИАЛ] Триал не активирован — продолжаем.");
                }

                // ======== ШАГ 8. ССЫЛКА ========
                await EditStatus(bot, chatId, statusMsgId, "🔗 [9] Получение ссылки...", ct);
                driver.Navigate().GoToUrl("https://velvetproxy.app/lk/list");
                Thread.Sleep(2000);

                var subWait = new WebDriverWait(driver, TimeSpan.FromSeconds(15));
                try
                {
                    var subLink = subWait.Until(d => d.FindElement(By.XPath("//a[contains(@class, 'NavListItem-module__root')]")));
                    ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", subLink);
                    Console.WriteLine($"[{chatId}] [ССЫЛКА] Клик по подписке выполнен.");
                    Thread.Sleep(2000);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[{chatId}] [ССЫЛКА] Не удалось кликнуть по подписке: {ex.Message}");
                }

                string? finalLink = null;
                var linkWait = new WebDriverWait(driver, TimeSpan.FromSeconds(15));
                try
                {
                    var setupLink = linkWait.Until(d => d.FindElement(
                        By.XPath("//a[contains(@class, 'Button-module__root') and .//span[text()='Установка и настройка']]")));
                    finalLink = setupLink.GetAttribute("href");
                }
                catch
                {
                    try
                    {
                        var vlv = driver.FindElement(By.CssSelector("a[href^='https://vlv.one/']"));
                        finalLink = vlv.GetAttribute("href");
                        Console.WriteLine($"[{chatId}] [ССЫЛКА] Найдена по href.");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[{chatId}] [ССЫЛКА] Ссылка не найдена: {ex.Message}");
                    }
                }

                if (string.IsNullOrEmpty(finalLink))
                    throw new Exception("Ссылка не найдена");

                Console.WriteLine($"[{chatId}] Финальная ссылка: {finalLink}");
                Console.Out.Flush();

                // Ссылки для импорта на домене velvetproxy.app
                var happRedirectUrl = $"https://k.velvetproxy.app/keys/r?app=happ&k={Uri.EscapeDataString($"happ://add/{finalLink}")}";
                var incyRedirectUrl = $"https://k.velvetproxy.app/keys/r?app=incy&k={Uri.EscapeDataString($"incy://add/{finalLink}")}";

                var keyboard = new InlineKeyboardMarkup(new[]
                {
                    new[] { InlineKeyboardButton.WithUrl("📲 Импортировать в HAPP", happRedirectUrl) },
                    new[] { InlineKeyboardButton.WithUrl("📲 Импортировать в INCY", incyRedirectUrl) },
                    new[] { InlineKeyboardButton.WithUrl("🌐 Открыть ссылку", finalLink) }
                });

                await bot.SendTextMessageAsync(chatId,
                    $"✅ *Готово!*\n\n📧 Email: `{email}`\n🔗 `{finalLink}`\n\nНажмите кнопку ниже:",
                    parseMode: ParseMode.Markdown, replyMarkup: keyboard, cancellationToken: ct);

                try { await bot.DeleteMessageAsync(chatId, statusMsgId, cancellationToken: ct); } catch { }
            }
            finally
            {
                try { driver.Quit(); } catch { }
            }
        }

        // ================= КАПЧА =================
        static bool CaptchaPresent(IWebDriver driver)
        {
            try
            {
                var iframes = driver.FindElements(By.TagName("iframe"));
                foreach (var f in iframes)
                {
                    var src = f.GetAttribute("src") ?? "";
                    if (src.Contains("smartcaptcha") && !src.Contains("backend"))
                    {
                        try
                        {
                            if (f.Displayed && f.Size.Width > 50 && f.Size.Height > 50) return true;
                        }
                        catch { }
                    }
                }
                return false;
            }
            catch { return false; }
        }

        static async Task SolveCaptchaIfPresent(ITelegramBotClient bot, long chatId, IWebDriver driver, CancellationToken ct)
        {
            for (int round = 0; round < 3; round++)
            {
                Console.WriteLine($"[{chatId}] [КАПЧА] Попытка {round + 1}/3. Ищем iframe...");
                Console.Out.Flush();

                IWebElement? captchaFrame = null;
                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(500);
                    var iframes = driver.FindElements(By.TagName("iframe"));
                    foreach (var f in iframes)
                    {
                        try
                        {
                            var src = f.GetAttribute("src") ?? "";
                            if (!src.Contains("smartcaptcha")) continue;
                            if (src.Contains("backend")) continue;
                            if (f.Size.Width > 50 && f.Size.Height > 50)
                            {
                                captchaFrame = f;
                                break;
                            }
                        }
                        catch { }
                    }
                    if (captchaFrame != null) break;
                }

                if (captchaFrame == null)
                {
                    Console.WriteLine($"[{chatId}] [КАПЧА] Видимый iframe не найден — капчи нет.");
                    return;
                }

                Console.WriteLine($"[{chatId}] [КАПЧА] Iframe найден. Ждём 2 сек...");
                Thread.Sleep(2000);

                try
                {
                    ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].scrollIntoView({block: 'center'});", captchaFrame);
                    Thread.Sleep(400);
                }
                catch { }

                byte[] screenshotBytes;
                try
                {
                    var screenshot = ((ITakesScreenshot)captchaFrame).GetScreenshot();
                    screenshotBytes = screenshot.AsByteArray;
                }
                catch
                {
                    var screenshot = ((ITakesScreenshot)driver).GetScreenshot();
                    screenshotBytes = screenshot.AsByteArray;
                }

                var captchaKeyboard = new InlineKeyboardMarkup(new[]
                {
                    new[] { InlineKeyboardButton.WithCallbackData("❌ Капчи нет / пропустить", "no_captcha") }
                });

                Message photoMsg;
                using (var ms = new MemoryStream(screenshotBytes))
                {
                    photoMsg = await bot.SendPhotoAsync(chatId, new InputFileStream(ms, $"captcha_{round + 1}.png"),
                        caption: $"🖼 Попытка {round + 1}/3. Введите текст с картинки или нажмите «Капчи нет».",
                        replyMarkup: captchaKeyboard,
                        cancellationToken: ct);
                }

                Console.WriteLine($"[{chatId}] [КАПЧА] Фото отправлено. Ждём ответ...");
                Console.Out.Flush();

                _captchaAnswers.TryRemove(chatId, out _);
                _captchaWaiting[chatId] = true;

                var deadline = DateTime.UtcNow.AddMinutes(5);
                while (!_captchaAnswers.ContainsKey(chatId) && DateTime.UtcNow < deadline)
                    await Task.Delay(200);

                _captchaWaiting.TryRemove(chatId, out _);

                try { await bot.DeleteMessageAsync(chatId, photoMsg.MessageId, cancellationToken: ct); } catch { }

                if (!_captchaAnswers.TryRemove(chatId, out var answer))
                {
                    Console.WriteLine($"[{chatId}] [КАПЧА] Таймаут ответа.");
                    throw new Exception("Время ожидания ответа на капчу истекло.");
                }

                Console.WriteLine($"[{chatId}] [КАПЧА] Получен ответ: '{answer}'");

                if (answer == "__SKIP__")
                {
                    Console.WriteLine($"[{chatId}] [КАПЧА] Пропускаем капчу.");
                    return;
                }

                driver.SwitchTo().Frame(captchaFrame);

                try
                {
                    var filled = (bool)((IJavaScriptExecutor)driver).ExecuteScript(@"
                        const answer = arguments[0];
                        const inputs = document.querySelectorAll('input');
                        for (const inp of inputs) {
                            if (inp.type === 'text' || !inp.type) {
                                const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
                                setter.call(inp, answer);
                                inp.dispatchEvent(new Event('input', { bubbles: true }));
                                inp.dispatchEvent(new Event('change', { bubbles: true }));
                                inp.blur();
                                return true;
                            }
                        }
                        return false;
                    ", answer);
                    Console.WriteLine($"[{chatId}] [КАПЧА] Поле заполнено: {filled}");
                }
                catch { }

                Thread.Sleep(800);

                bool clicked = false;
                var buttonSelectors = new[]
                {
                    "button[data-testid='submit']",
                    "button.CaptchaButton",
                    "button[type='submit']",
                    "button.AdvancedCaptcha_submit"
                };

                foreach (var sel in buttonSelectors)
                {
                    try
                    {
                        var btn = driver.FindElements(By.CssSelector(sel)).FirstOrDefault();
                        if (btn != null && btn.Displayed && btn.Enabled)
                        {
                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].scrollIntoView({block:'center'});", btn);
                            Thread.Sleep(200);
                            try { btn.Click(); } catch { ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", btn); }
                            Console.WriteLine($"[{chatId}] [КАПЧА] ✅ Клик по '{sel}'");
                            clicked = true;
                            break;
                        }
                    }
                    catch { }
                }

                Console.WriteLine($"[{chatId}] [КАПЧА] ИТОГ клика: {clicked}");
                Console.Out.Flush();

                driver.SwitchTo().DefaultContent();

                Console.WriteLine($"[{chatId}] [КАПЧА] Ждём закрытия капчи...");
                bool solved = false;
                for (int i = 0; i < 30; i++)
                {
                    Thread.Sleep(500);
                    if (!CaptchaPresent(driver))
                    {
                        solved = true;
                        Console.WriteLine($"[{chatId}] [КАПЧА] ✅ Капча решена!");
                        break;
                    }
                }

                if (solved) return;
                Console.WriteLine($"[{chatId}] [КАПЧА] ❌ Не принята, новая попытка.");
            }

            throw new Exception("Не удалось решить капчу за 3 попытки.");
        }

        static async Task EditStatus(ITelegramBotClient bot, long chatId, int messageId, string text, CancellationToken ct)
        {
            try { await bot.EditMessageTextAsync(chatId, messageId, text, cancellationToken: ct); } catch { }
        }

        static Task HandleErrorAsync(ITelegramBotClient bot, Exception exception, CancellationToken ct)
        {
            Console.WriteLine($"❌ Ошибка: {exception.Message}");
            Console.Out.Flush();
            return Task.CompletedTask;
        }
    }

    // ================= TMAILOR CLIENT =================
    public class TmailorClient
    {
        private readonly HttpClient _http;
        private const string BaseUrl = "https://open-api.tmailor.com";
        private readonly string _apiKey;

        public TmailorClient()
        {
            _http = new HttpClient();
            _apiKey = Environment.GetEnvironmentVariable("TMAILOR_API_KEY") 
                ?? throw new InvalidOperationException("Переменная TMAILOR_API_KEY не задана");
            
            _http.DefaultRequestHeaders.Add("Authorization", $"Bearer {_apiKey}");
            _http.DefaultRequestHeaders.Add("User-Agent", "VelvetBot/1.0");
        }

        public async Task<(string email, string token)> CreateInboxAsync()
        {
            var response = await _http.PostAsync($"{BaseUrl}/v1/mailboxes", null);
            
            if (!response.IsSuccessStatusCode)
            {
                var err = await response.Content.ReadAsStringAsync();
                throw new Exception($"Ошибка создания почты Tmailor: {response.StatusCode}. {err}");
            }

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            
            // Ищем поля, в зависимости от структуры ответа Tmailor
            string email = doc.RootElement.TryGetProperty("email", out var e) ? e.GetString()! 
                         : doc.RootElement.TryGetProperty("address", out var a) ? a.GetString()! 
                         : throw new Exception("Не удалось найти email в ответе Tmailor");

            string token = doc.RootElement.TryGetProperty("token", out var t) ? t.GetString()! 
                         : doc.RootElement.TryGetProperty("id", out var i) ? i.GetString()! 
                         : throw new Exception("Не удалось найти token в ответе Tmailor");

            return (email, token);
        }

        public async Task<List<TempMailMessage>> GetMessagesAsync(string token)
        {
            // Tmailor использует токен ящика для получения писем
            var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/messages");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            var response = await _http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return new List<TempMailMessage>();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            
            var messages = new List<TempMailMessage>();
            
            JsonElement array;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                array = doc.RootElement;
            else if (doc.RootElement.TryGetProperty("messages", out var mArr))
                array = mArr;
            else
                return messages;

            foreach (var m in array.EnumerateArray())
            {
                messages.Add(new TempMailMessage
                {
                    Id = m.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                    From = m.TryGetProperty("from", out var f) ? f.GetString() ?? "" : ""
                });
            }
            return messages;
        }

        public async Task<string> GetMessageContentAsync(string token, string messageId)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/messages/{messageId}");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            var response = await _http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return "";

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            
            // Tmailor отдает "text" и "html". Берем text для поиска OTP
            return doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" :
                   doc.RootElement.TryGetProperty("html", out var h) ? h.GetString() ?? "" : "";
        }
    }

    public class TempMailMessage
    {
        public string Id { get; set; } = "";
        public string From { get; set; } = "";
    }
}
