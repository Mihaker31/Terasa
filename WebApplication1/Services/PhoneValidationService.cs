using System.Text.RegularExpressions;

namespace WebApplication1.Services
{
    public static class PhoneValidationService
    {
        // Valid Ukrainian operator & major regional prefixes after 380
        private static readonly HashSet<string> ValidUaPrefixes = new()
        {
            "39", "50", "63", "66", "67", "68", "73", "75", "77",
            "91", "92", "93", "94", "95", "96", "97", "98", "99",
            "31", "32", "33", "34", "35", "36", "37", "38",
            "41", "43", "44", "45", "46", "47", "48",
            "51", "52", "53", "54", "55", "56", "57",
            "61", "62", "64", "65"
        };

        public static bool TryValidateUkrainianPhone(string? raw, out string normalizedDigits, out string formatted, out string error)
        {
            normalizedDigits = string.Empty;
            formatted = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "Вкажіть номер телефону у форматі +380XXXXXXXXX";
                return false;
            }

            string trimmed = raw.Trim();
            // Reject letters inside phone number
            if (Regex.IsMatch(trimmed, @"[a-zA-Zа-яА-ЯіІїЇєЄ]"))
            {
                error = "Номер телефону не може містити літери";
                return false;
            }

            string digits = Regex.Replace(trimmed, @"\D", "");

            if (digits.Length == 10 && digits.StartsWith("0"))
                digits = "38" + digits;
            else if (digits.Length == 9 && !digits.StartsWith("0"))
                digits = "380" + digits;

            if (digits.Length != 12 || !digits.StartsWith("380"))
            {
                error = "Невірний номер телефону. Потрібен український формат: +380XXXXXXXXX (рівно 12 цифр)";
                return false;
            }

            string prefix = digits.Substring(3, 2);
            if (!ValidUaPrefixes.Contains(prefix))
            {
                error = $"Невідомий код оператора/міста «0{prefix}». Перевірте номер телефону";
                return false;
            }

            string subscriber = digits.Substring(5, 7);
            if (subscriber.Distinct().Count() == 1)
            {
                error = "Введіть реальний номер телефону";
                return false;
            }

            normalizedDigits = digits;
            formatted = "+" + digits;
            return true;
        }

        public static bool TryValidatePhoneOrTelegram(string? raw, out string normalizedContact, out string error)
        {
            normalizedContact = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "Вкажіть телефон (+380XXXXXXXXX) або Telegram (@username)";
                return false;
            }

            string trimmed = raw.Trim();
            if (trimmed.StartsWith("@"))
            {
                if (!Regex.IsMatch(trimmed, @"^@[a-zA-Z][a-zA-Z0-9_]{4,31}$"))
                {
                    error = "Невірний Telegram-нік. Приклад: @my_name (5–32 латинські символи)";
                    return false;
                }
                normalizedContact = trimmed;
                return true;
            }

            if (TryValidateUkrainianPhone(trimmed, out _, out string formatted, out error))
            {
                normalizedContact = formatted;
                return true;
            }
            return false;
        }
    }
}
