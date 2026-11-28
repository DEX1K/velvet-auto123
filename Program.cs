using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;
using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace VelvetVpnAutomator
{
    class Program
    {
        // --- НОВЫЙ МЕТОД ДЛЯ TELEGRAM ---
        private static async Task SendToTelegram(string message)
        {
            string token = "8991483862:AAExVgXnU_wt_MzWw_tRR7PvJIcDZVz6Z08"; // ← ВСТАВЬ СВОЙ
            string chatId = "1584684329";          // ← ВСТАВЬ СВОЙ
            using var http = new HttpClient();
            var url = $"https://api.telegram.org/bot{token}/sendMessage";
            var data = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("chat_id", chatId),
                new KeyValuePair<string, string>("text", message),
                new KeyValuePair<string, string>("parse_mode", "HTML")
            });
            await http.PostAsync(url, data);
        }

        static async Task Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("=== Velvet VPN Automator ===\n");

            // 1. СОЗДАЁМ ВРЕМЕННУЮ ПОЧТУ
            Console.WriteLine("[1] Создание временной почты...");
            var tempMail = new TempMailPortalClient();
            var (email, token) = await tempMail.CreateInboxAsync();
            Console.WriteLine($"    ✅ Email: {email}");

            // 2. ЗАПУСКАЕМ БРАУЗЕР
            Console.WriteLine("[2] Запуск браузера...");
            var options = new ChromeOptions();
            options.AddArgument("--disable-gpu");
            options.AddArgument("--no-sandbox");
            options.AddArgument("--disable-blink-features=AutomationControlled");
            options.AddExcludedArgument("enable-automation");
            options.AddAdditionalOption("useAutomationExtension", false);

            using var driver = new ChromeDriver(options);
            var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(30));

            try
            {
                // 3. ЗАГРУЗКА СТРАНИЦЫ
                Console.WriteLine("[3] Загрузка страницы Velvet VPN...");
                driver.Navigate().GoToUrl("https://velvetproxy.app/auth/email");
                wait.Until(d => d.FindElement(By.CssSelector("input[type='email']")));
                Console.WriteLine("    ✅ Страница загружена");

                // 4. ВВОД EMAIL
                Console.WriteLine("    → Ввод email...");
                var emailInput = driver.FindElement(By.CssSelector("input[type='email']"));
                emailInput.Clear();
                emailInput.SendKeys(email);

                // 5. ГАЛОЧКИ
                Console.WriteLine("    → Отмечаем галочки...");
                try
                {
                    var checkboxes = wait.Until(d => d.FindElements(By.XPath("//input[@type='checkbox']")));
                    if (checkboxes.Count >= 2) 
                    {
                        if (!checkboxes[0].Selected)
                        {
                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", checkboxes[0]);
                            Console.WriteLine("    → Капча-галочка отмечена");
                        }

                        bool consentChecked = false;
                        for (int attempt = 0; attempt < 5; attempt++)
                        {
                            try
                            {
                                ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", checkboxes[1]);
                                Thread.Sleep(150);
                                bool isChecked = (bool)((IJavaScriptExecutor)driver).ExecuteScript("return arguments[0].checked;", checkboxes[1]);
                                if (isChecked)
                                {
                                    consentChecked = true;
                                    Console.WriteLine("    → Согласие отмечено");
                                    break;
                                }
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
                                if (isChecked)
                                {
                                    consentChecked = true;
                                    Console.WriteLine("    → Согласие отмечено через label");
                                }
                            }
                            catch { }
                        }

                        if (!consentChecked)
                        {
                            Console.WriteLine("    ⚠️ Принудительно через JS...");
                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].checked = true;", checkboxes[1]);
                            ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].dispatchEvent(new Event('change', { bubbles: true }));", checkboxes[1]);
                            Console.WriteLine("    → Принудительно установлено checked=true");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"    ⚠️ Ошибка при отметке галочек: {ex.Message}");
                }

                // 6. ОТПРАВКА ФОРМЫ
                Console.WriteLine("    → Отправка формы...");
                Thread.Sleep(1000);
                emailInput.SendKeys(Keys.Enter);
                Console.WriteLine("    ✅ Форма отправлена");

                // ---- ПРОВЕРКА СТРАНИЦЫ /auth/email-confirm ----
                bool onConfirmPage = false;
                int attempts = 0;

                while (!onConfirmPage && attempts < 10)
                {
                    Thread.Sleep(1500);

                    if (driver.Url.Contains("/auth/email-confirm"))
                    {
                        onConfirmPage = true;
                        Console.WriteLine("    ✅ Переход на /auth/email-confirm выполнен");
                        break;
                    }

                    Console.WriteLine("    ⚠️ Не на странице /auth/email-confirm, делаем 3 refresh...");
                    for (int i = 0; i < 3; i++)
                    {
                        driver.Navigate().Refresh();
                        Thread.Sleep(800);
                        Console.WriteLine($"    → Refresh {i+1}/3 выполнен");
                    }

                    if (driver.Url.Contains("/auth/email-confirm"))
                    {
                        onConfirmPage = true;
                        Console.WriteLine("    ✅ Переход на /auth/email-confirm выполнен после refresh");
                        break;
                    }

                    Console.WriteLine("    ⏳ Всё ещё не на /auth/email-confirm. Повторяем регистрацию...");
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
                    Console.WriteLine("    → Форма повторно отправлена");
                }

                if (!onConfirmPage)
                    throw new Exception("Не удалось перейти на /auth/email-confirm после 10 попыток");

                // 7. ПОИСК ПОЛЯ OTP
                Console.WriteLine("[4] Ожидание поля OTP...");
                IWebElement? otpInput = null;
                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(500);
                    try
                    {
                        otpInput = driver.FindElement(By.CssSelector("input[class*='input'], input[class*='field']"));
                        if (otpInput.Displayed && otpInput.GetAttribute("type") != "email")
                        {
                            Console.WriteLine($"    ✅ Поле OTP найдено (попытка {i+1})");
                            break;
                        }
                    }
                    catch { }
                }
                if (otpInput == null) throw new Exception("Поле OTP не найдено за 30 секунд");

                // 8. ПОЛУЧЕНИЕ OTP
                Console.WriteLine("[5] Получение OTP...");
                string? otp = null;
                for (int attempt = 0; attempt < 15; attempt++)
                {
                    Thread.Sleep(150);
                    Console.WriteLine($"    → Проверка почты... ({attempt+1}/15)");
                    var messages = await tempMail.GetMessagesAsync(token);
                    if (messages.Count > 0)
                    {
                        var body = await tempMail.GetMessageContentAsync(token, messages[0].Id);
                        var cleaned = body.Replace("\n", " ").Replace("\r", " ").Replace("\t", " ");
                        var matches = Regex.Matches(cleaned, @"\b(\d{6})\b");
                        foreach (Match m in matches)
                        {
                            string candidate = m.Groups[1].Value;
                            if (candidate != "180831" && candidate != "000000")
                            {
                                otp = candidate;
                                Console.WriteLine($"    ✅ OTP: {otp}");
                                break;
                            }
                        }
                        if (!string.IsNullOrEmpty(otp)) break;
                    }
                }
                if (string.IsNullOrEmpty(otp)) throw new Exception("OTP не получен");

                // 9. ВВОД OTP
                otpInput.SendKeys(otp);

                IWebElement? confirmBtn = null;
                for (int i = 0; i < 5; i++)
                {
                    try { confirmBtn = driver.FindElement(By.XPath("//button[contains(text(),'Подтвердить')]")); break; }
                    catch { Thread.Sleep(300); }
                }
                if (confirmBtn != null) ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", confirmBtn);
                Thread.Sleep(2000);

                // 10. АКТИВАЦИЯ ТРИАЛА
                Console.WriteLine("[6] Активация триала...");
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
                            Console.WriteLine($"    → Кнопка нажата (попытка {attempt+1}/3)");

                            try
                            {
                                var shortWait = new WebDriverWait(driver, TimeSpan.FromSeconds(3));
                                shortWait.Until(d => d.Url.Contains("/lk/list"));
                                trialActivated = true;
                                Console.WriteLine("    ✅ Переход на /lk/list выполнен");
                                break;
                            }
                            catch (WebDriverTimeoutException)
                            {
                                Console.WriteLine($"    ⏳ Попытка {attempt+1}/3: не перешли за 3 сек, повторяем...");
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
                            Console.WriteLine($"    ⚠️ Ошибка при активации: {ex.Message}");
                            driver.Navigate().Refresh();
                            Thread.Sleep(1000);
                        }
                    }

                    if (!trialActivated)
                    {
                        Console.WriteLine("    → Принудительный переход на /lk/list...");
                        driver.Navigate().GoToUrl("https://velvetproxy.app/lk/list");
                        Thread.Sleep(1000);
                    }
                }
                else
                {
                    Console.WriteLine("    → Уже на /lk/list или другой странице, пропускаем активацию");
                }

                // 11. ПЕРЕХОД К ПОДПИСКАМ
                Console.WriteLine("[7] Переход к подпискам...");
                driver.Navigate().GoToUrl("https://velvetproxy.app/lk/list");
                Thread.Sleep(800);

                var subscriptionLink = wait.Until(d => d.FindElement(By.XPath("//a[contains(@class, 'NavListItem-module__root')]")));
                ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", subscriptionLink);
                Thread.Sleep(800);

                // 12. ФИНАЛЬНАЯ ССЫЛКА + ОТПРАВКА В TELEGRAM
                Console.WriteLine("[8] Получение ссылки...");
                try { driver.Manage().Window.Maximize(); } catch { }
                var setupLink = wait.Until(d => d.FindElement(By.XPath("//a[contains(@class, 'Button-module__root') and .//span[text()='Установка и настройка']]")));
                string finalLink = setupLink.GetAttribute("href");
                Console.WriteLine($"\n🔗 Финальная ссылка: {finalLink}");

                System.IO.File.AppendAllText("accounts.txt", $"{email}:{finalLink}\n");
                Console.WriteLine("✅ Сохранено в accounts.txt");

                // ОТПРАВКА В TELEGRAM
                if (!string.IsNullOrEmpty(finalLink))
                {
                    string tgMessage = $"✅ Новая подписка Velvet VPN!\n📧 {email}\n🔗 {finalLink}";
                    var button = InlineKeyboardButton.WithUrl("🌐 Перейти по ссылке", finalLink);
                    var keyboard = new InlineKeyboardMarkup(button);
                    await SendToTelegram(tgMessage);
                    Console.WriteLine("✅ Отправлено в Telegram");
                }
                else
                {
                    Console.WriteLine("⚠️ Ссылка пуста, в Telegram не отправлено");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Ошибка: {ex.Message}");
            }
            driver.Close();
            Console.WriteLine("\n[+] Готово. Нажми любую клавишу...");
            Console.ReadKey();
        }
    }

    // --- КЛИЕНТ ДЛЯ TEMPMAILPORTAL (без изменений) ---
    public class TempMailPortalClient
    {
        private readonly HttpClient _http = new HttpClient();
        private const string BaseUrl = "https://api.tempmailportal.com/api";

        public TempMailPortalClient() => _http.DefaultRequestHeaders.Add("User-Agent", "Dalboebov/1.0");

        public async Task<(string email, string token)> CreateInboxAsync()
        {
            var resp = await _http.PostAsync($"{BaseUrl}/inbox", null);
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            return (doc.RootElement.GetProperty("address").GetString()!, doc.RootElement.GetProperty("token").GetString()!);
        }

        public async Task<List<TempMailMessage>> GetMessagesAsync(string token)
        {
            _http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var resp = await _http.GetAsync($"{BaseUrl}/messages");
            if (!resp.IsSuccessStatusCode) return new List<TempMailMessage>();
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray().Select(m => new TempMailMessage
            {
                Id = m.GetProperty("id").GetString()!,
                From = m.TryGetProperty("from", out var f) ? f.GetString() ?? "" : ""
            }).ToList();
        }

        public async Task<string> GetMessageContentAsync(string token, string messageId)
        {
            _http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var resp = await _http.GetAsync($"{BaseUrl}/messages/{messageId}");
            if (!resp.IsSuccessStatusCode) return "";
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("html", out var h) ? h.GetString() ?? "" :
                   doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        }
    }

    public class TempMailMessage
    {
        public string Id { get; set; } = "";
        public string From { get; set; } = "";
    }
}