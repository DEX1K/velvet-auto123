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
        
        private static readonly ConcurrentDictionary<long, bool> _runningUsers = new();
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

                if (_captchaWaiting.ContainsKey(chatId) && _captchaWaiting[chatId])
                {
                    try { await bot.DeleteMessageAsync(chatId, msg.MessageId, cancellationToken: ct); } catch { }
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
            catch (Exception ex) { Console.WriteLine($"❌ Ошибка в HandleUpdateAsync: {ex.Message}"); }
        }

        static async Task HandleCallbackQuery(ITelegramBotClient bot, CallbackQuery callback, CancellationToken ct)
        {
            var chatId = callback.Message!.Chat.Id;
            var data = callback.Data ?? "";

            if (data == "new_account") { _ = Task.Run(() => StartAutomation(bot, chatId, ct)); return; }

            if (data == "no_captcha")
            {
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
            var tempMail = new TempmailAiClient();

            await EditStatus(bot, chatId, statusMsgId, "📧 [1] Создание почты...", ct);
            var (email, token) = await tempMail.CreateInboxAsync();
            Console.WriteLine($"[{chatId}] Email: {email}");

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

            var service = ChromeDriverService.CreateDefaultService();
            service.HideCommandPromptWindow = true;
            service.SuppressInitialDiagnosticInformation = true;

            using var driver = new ChromeDriver(service, options, TimeSpan.FromSeconds(60));
            var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(30));

            try
            {
                // ======== ШАГ 1. РЕГИСТРАЦИЯ ========
                await EditStatus(bot, chatId, statusMsgId, "📝 [3] Открытие страницы...", ct);
                driver.Navigate().GoToUrl("https://velvetproxy.app/auth/email");
                wait.Until(d => d.FindElement(By.CssSelector("input[type='email']")));
                Thread.Sleep(1000);

                await EditStatus(bot, chatId, statusMsgId, "🖼 [4] Решение капчи...", ct);
                await SolveCaptchaIfPresent(bot, chatId, driver, ct);

                await EditStatus(bot, chatId, statusMsgId, "📧 [5] Заполнение формы...", ct);
                var emailInput = driver.FindElement(By.CssSelector("input[type='email']"));
                emailInput.Clear();
                emailInput.SendKeys(email);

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
                catch (Exception ex) { Console.WriteLine($"[{chatId}] [ФОРМА] Ошибка галочек: {ex.Message}"); }

                await EditStatus(bot, chatId, statusMsgId, "📤 [6] Отправка формы...", ct);
                Thread.Sleep(500);
                emailInput.SendKeys(Keys.Enter);

                bool onConfirmPage = false;
                for (int attempt = 0; attempt < 15; attempt++)
                {
                    Thread.Sleep(800);
                    if (driver.Url.Contains("/auth/email-confirm")) { onConfirmPage = true; break; }
                    if (CaptchaPresent(driver))
                    {
                        await SolveCaptchaIfPresent(bot, chatId, driver, ct);
                        emailInput.SendKeys(Keys.Enter);
                    }
                }
                if (!onConfirmPage) throw new Exception($"Не перешли на /auth/email-confirm. URL: {driver.Url}");

                await EditStatus(bot, chatId, statusMsgId, "🔑 [7] Ожидание OTP...", ct);

                bool otpFieldFound = false;
                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(300);
                    try
                    {
                        var el = driver.FindElement(By.CssSelector("input[class*='input'], input[class*='field']"));
                        if (el.Displayed && el.GetAttribute("type") != "email") { otpFieldFound = true; break; }
                    }
                    catch { }
                }
                if (!otpFieldFound) throw new Exception("Поле OTP не найдено");

                string? otp = null;
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    Thread.Sleep(1000);
                    var messages = await tempMail.GetMessagesAsync(token);
                    if (messages.Count > 0)
                    {
                        var msg = messages[0];
                        if (!string.IsNullOrEmpty(msg.VerificationCode) && msg.VerificationCode != "180831" && msg.VerificationCode != "000000")
                        {
                            otp = msg.VerificationCode;
                            break;
                        }
                    }
                }
                if (string.IsNullOrEmpty(otp)) throw new Exception("OTP не получен");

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
                }
                catch { try { otpInput.Clear(); otpInput.SendKeys(otp); } catch { } }
                Thread.Sleep(400);

                bool submitted = false;
                var submitSelectors = new[] { "//button[contains(., 'Подтвердить')]", "//button[contains(., 'Next')]", "//button[contains(., 'Продолжить')]", "//button[contains(., 'Continue')]", "//button[@type='submit']" };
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
                                submitted = true;
                                break;
                            }
                        }
                        if (submitted) break;
                    }
                    catch { }
                }
                if (!submitted) { try { otpInput.SendKeys(Keys.Enter); } catch { } }
                Thread.Sleep(2000);

                // ======== ШАГ 2. АКТИВАЦИЯ ТРИАЛА (Скриншот 1 и 2) ========
                await EditStatus(bot, chatId, statusMsgId, "🎁 [8] Активация триала...", ct);
                
                if (driver.Url.Contains("/lk/welcome"))
                {
                    bool trialActivated = false;
                    for (int attempt = 0; attempt < 5 && !trialActivated; attempt++)
                    {
                        try
                        {
                            Thread.Sleep(1000);
                            
                            // Если вылезла капча перед активацией
                            if (CaptchaPresent(driver)) 
                            { 
                                await SolveCaptchaIfPresent(bot, chatId, driver, ct); 
                                Thread.Sleep(1000); 
                            }

                            // Ищем кнопку "Начать пробную подписку"
                            IWebElement? trialBtn = null;
                            try { trialBtn = driver.FindElement(By.XPath("//*[contains(text(), 'Начать пробную подписку')]")); } catch { }
                            if (trialBtn == null) try { trialBtn = driver.FindElement(By.XPath("//*[contains(text(), 'Начать пробную')]")); } catch { }

                            if (trialBtn == null) 
                            { 
                                Console.WriteLine($"[{chatId}] [ТРИАЛ] Кнопка не найдена — вероятно, триал уже активирован.");
                                trialActivated = true; 
                                break; 
                            }

                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].scrollIntoView({block:'center'});", trialBtn);
                            Thread.Sleep(300);
                            try { trialBtn.Click(); } catch { ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", trialBtn); }
                            
                            Thread.Sleep(3000); // Ждем ответа
                            
                            // Если после нажатия появилась капча (Скриншот 2)
                            if (CaptchaPresent(driver)) 
                            { 
                                await SolveCaptchaIfPresent(bot, chatId, driver, ct); 
                                Thread.Sleep(2000); 
                            }

                            if (driver.Url.Contains("/lk/list") || !driver.Url.Contains("/lk/welcome")) 
                            { 
                                trialActivated = true; 
                                break; 
                            }
                        }
                        catch { Thread.Sleep(1000); }
                    }
                }

                // ======== ШАГ 3. ПОДПИСКА И НАСТРОЙКА (Скриншот 3, 4, 5) ========
                await EditStatus(bot, chatId, statusMsgId, "🔗 [9] Получение ключа...", ct);
                driver.Navigate().GoToUrl("https://velvetproxy.app/lk/list");
                Thread.Sleep(3000); // Ждем загрузки списка

                // 1. Кликаем на карточку подписки (Скриншот 3)
                try
                {
                    // Ищем элемент, содержащий текст "Подписка #"
                    var subLink = wait.Until(d => d.FindElement(By.XPath("//*[contains(text(), 'Подписка #')]/ancestor::a | //*[contains(text(), 'Подписка #')]/ancestor::div[contains(@class, 'NavListItem')]")));
                    ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].scrollIntoView({block:'center'});", subLink);
                    Thread.Sleep(300);
                    ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", subLink);
                    Thread.Sleep(2000); // Ждем перехода на страницу подписки
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[{chatId}] [ССЫЛКА] Не удалось кликнуть по подписке: {ex.Message}");
                }

                // 2. Кликаем "Установка и настройка" (Скриншот 4)
                try
                {
                    var setupBtn = wait.Until(d => d.FindElement(By.XPath("//*[contains(text(), 'Установка и настройка')]")));
                    ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].scrollIntoView({block:'center'});", setupBtn);
                    Thread.Sleep(300);
                    ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", setupBtn);
                    Thread.Sleep(2500); // Ждем загрузки страницы /setup
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[{chatId}] [ССЫЛКА] Не удалось нажать кнопку настройки: {ex.Message}");
                }

                // 3. Забираем сам ключ со страницы (Скриншот 5)
                string? finalLink = null;
                try
                {
                    finalLink = (string)((IJavaScriptExecutor)driver).ExecuteScript(@"
                        // Пытаемся найти input, в котором лежит ссылка (с атрибутом readonly)
                        var input = document.querySelector('input[readonly]');
                        if (input && input.value && input.value.startsWith('http')) return input.value;
                        
                        // Если это не инпут, ищем любые ссылки на странице, кроме velvetproxy
                        var links = document.querySelectorAll('a');
                        for (var i = 0; i < links.length; i++) {
                            if (links[i].href && links[i].href.startsWith('http') && !links[i].href.includes('velvetproxy.app')) {
                                return links[i].href;
                            }
                        }
                        
                        // Если вообще ничего не нашли, парсим текст всей страницы регуляркой
                        var text = document.body.innerText;
                        var match = text.match(/https:\/\/[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}\/[^\s]+/g);
                        if (match) {
                            for (var i = 0; i < match.length; i++) {
                                if (!match[i].includes('velvetproxy.app')) return match[i];
                            }
                        }
                        return null;
                    ");
                }
                catch { }

                if (string.IsNullOrEmpty(finalLink))
                    throw new Exception("Ссылка-ключ не найдена на странице установки");

                Console.WriteLine($"[{chatId}] Финальный ключ: {finalLink}");

                // ======== ШАГ 4. ОТПРАВКА В ТГ ========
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
                        try { if (f.Displayed && f.Size.Width > 50 && f.Size.Height > 50) return true; } catch { }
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
                            if (src.Contains("smartcaptcha") && !src.Contains("backend") && f.Size.Width > 50)
                            { captchaFrame = f; break; }
                        }
                        catch { }
                    }
                    if (captchaFrame != null) break;
                }

                if (captchaFrame == null) return;

                Thread.Sleep(2000);
                try { ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].scrollIntoView({block: 'center'});", captchaFrame); Thread.Sleep(400); } catch { }

                byte[] screenshotBytes;
                try { screenshotBytes = ((ITakesScreenshot)captchaFrame).GetScreenshot().AsByteArray; }
                catch { screenshotBytes = ((ITakesScreenshot)driver).GetScreenshot().AsByteArray; }

                var captchaKeyboard = new InlineKeyboardMarkup(new[] { new[] { InlineKeyboardButton.WithCallbackData("❌ Капчи нет / пропустить", "no_captcha") } });

                Message photoMsg;
                using (var ms = new MemoryStream(screenshotBytes))
                {
                    photoMsg = await bot.SendPhotoAsync(chatId, new InputFileStream(ms, $"captcha_{round + 1}.png"), caption: $"🖼 Введите текст с картинки или нажмите «Капчи нет».", replyMarkup: captchaKeyboard, cancellationToken: ct);
                }

                _captchaAnswers.TryRemove(chatId, out _);
                _captchaWaiting[chatId] = true;

                var deadline = DateTime.UtcNow.AddMinutes(5);
                while (!_captchaAnswers.ContainsKey(chatId) && DateTime.UtcNow < deadline) await Task.Delay(200);

                _captchaWaiting.TryRemove(chatId, out _);
                try { await bot.DeleteMessageAsync(chatId, photoMsg.MessageId, cancellationToken: ct); } catch { }

                if (!_captchaAnswers.TryRemove(chatId, out var answer)) throw new Exception("Таймаут капчи.");
                if (answer == "__SKIP__") return;

                driver.SwitchTo().Frame(captchaFrame);
                try
                {
                    ((IJavaScriptExecutor)driver).ExecuteScript(@"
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
                }
                catch { }
                Thread.Sleep(800);

                var buttonSelectors = new[] { "button[data-testid='submit']", "button.CaptchaButton", "button[type='submit']", "button.AdvancedCaptcha_submit" };
                foreach (var sel in buttonSelectors)
                {
                    try
                    {
                        var btn = driver.FindElements(By.CssSelector(sel)).FirstOrDefault();
                        if (btn != null && btn.Displayed && btn.Enabled) { try { btn.Click(); } catch { ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", btn); } break; }
                    }
                    catch { }
                }
                driver.SwitchTo().DefaultContent();

                for (int i = 0; i < 30; i++)
                {
                    Thread.Sleep(500);
                    if (!CaptchaPresent(driver)) return;
                }
            }
            throw new Exception("Не удалось решить капчу.");
        }

        static async Task EditStatus(ITelegramBotClient bot, long chatId, int messageId, string text, CancellationToken ct)
        {
            try { await bot.EditMessageTextAsync(chatId, messageId, text, cancellationToken: ct); } catch { }
        }

        static Task HandleErrorAsync(ITelegramBotClient bot, Exception exception, CancellationToken ct)
        {
            Console.WriteLine($"❌ Ошибка: {exception.Message}");
            return Task.CompletedTask;
        }
    }

    // ================= TEMPMAIL.AI CLIENT =================
    public class TempmailAiClient
    {
        private readonly HttpClient _http;
        private const string BaseUrl = "https://www.tempmail.ai/api/v1";

        public TempmailAiClient()
        {
            _http = new HttpClient();
            _http.DefaultRequestHeaders.Add("User-Agent", "VelvetBot/1.0");
        }

        public async Task<(string email, string token)> CreateInboxAsync()
        {
            var createContent = new StringContent("{}", Encoding.UTF8, "application/json");
            var createResp = await _http.PostAsync($"{BaseUrl}/accounts", createContent);
            if (!createResp.IsSuccessStatusCode) { var err = await createResp.Content.ReadAsStringAsync(); throw new Exception($"Ошибка создания почты: {createResp.StatusCode}. {err}"); }

            var createJson = await createResp.Content.ReadAsStringAsync();
            using var createDoc = JsonDocument.Parse(createJson);
            var address = createDoc.RootElement.GetProperty("address").GetString()!;
            var password = createDoc.RootElement.GetProperty("password").GetString()!;

            var tokenPayload = JsonSerializer.Serialize(new { address, password });
            var tokenContent = new StringContent(tokenPayload, Encoding.UTF8, "application/json");
            var tokenResp = await _http.PostAsync($"{BaseUrl}/token", tokenContent);
            if (!tokenResp.IsSuccessStatusCode) { var err = await tokenResp.Content.ReadAsStringAsync(); throw new Exception($"Ошибка токена: {tokenResp.StatusCode}. {err}"); }

            var tokenJson = await tokenResp.Content.ReadAsStringAsync();
            using var tokenDoc = JsonDocument.Parse(tokenJson);
            var token = tokenDoc.RootElement.GetProperty("token").GetString()!;

            return (address, token);
        }

        public async Task<List<TempMailMessage>> GetMessagesAsync(string token)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/messages");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            var response = await _http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return new List<TempMailMessage>();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var messages = new List<TempMailMessage>();
            if (!doc.RootElement.TryGetProperty("items", out var itemsArray)) return messages;

            foreach (var item in itemsArray.EnumerateArray())
            {
                messages.Add(new TempMailMessage
                {
                    Id = item.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                    From = item.TryGetProperty("from", out var f) ? f.GetString() ?? "" : "",
                    Subject = item.TryGetProperty("subject", out var s) ? s.GetString() ?? "" : "",
                    VerificationCode = item.TryGetProperty("verification_code", out var vc) ? vc.GetString() : null
                });
            }
            return messages;
        }

        public Task<string> GetMessageContentAsync(string token, string messageId) => Task.FromResult("");
    }

    public class TempMailMessage
    {
        public string Id { get; set; } = "";
        public string From { get; set; } = "";
        public string Subject { get; set; } = "";
        public string? VerificationCode { get; set; }
    }
}
