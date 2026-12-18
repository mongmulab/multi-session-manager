using System.Globalization;
using System.Windows.Markup;

namespace MultiSessionManager.Localization;

/// <summary>
/// 화면 글자를 한국어·영어로 낸다. 언어는 앱이 뜰 때 한 번 정하고, 바꾸면 다시 시작해야 반영된다
/// (켜 둔 창의 글자를 바꿔 끼우는 일은 하지 않는다. 그만큼 단순하다).
/// 낱말 표는 <see cref="Strings"/> 에 있다. 두 언어의 열쇠가 같은지는 시험이 지킨다.
/// </summary>
public static class Loc
{
    public const string Auto = "auto";
    public static readonly string[] Languages = ["ko", "en"];

    /// <summary>지금 쓰는 언어(ko · en). 시험은 기본값 ko 로 돈다.</summary>
    public static string Language { get; private set; } = "ko";

    /// <summary>
    /// 설정값(auto · ko · en)으로 언어를 정한다. 환경 변수 MSM_LANGUAGE 가 있으면 그것이 이긴다(시험이 글자로 판정할 때 쓴다).
    /// </summary>
    public static void Use(string? setting) =>
        Language = Resolve(Environment.GetEnvironmentVariable("MSM_LANGUAGE") is { Length: > 0 } forced ? forced : setting, CultureInfo.CurrentUICulture);

    internal static string Resolve(string? setting, CultureInfo uiCulture)
    {
        if (setting is not null && Languages.Contains(setting.ToLowerInvariant()))
            return setting.ToLowerInvariant();
        return uiCulture.TwoLetterISOLanguageName == "ko" ? "ko" : "en";
    }

    public static string T(string key)
    {
        var table = Language == "en" ? Strings.En : Strings.Ko;
        if (table.TryGetValue(key, out var text)) return text;
        // 표에 없는 열쇠는 열쇠 그대로 보인다. 빈칸보다 찾기 쉽다.
        return Strings.Ko.TryGetValue(key, out var fallback) ? fallback : key;
    }

    public static string F(string key, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(key), args);
}

/// <summary>XAML 에서 <c>{l:T 열쇠}</c> 로 쓴다.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string key) : MarkupExtension
{
    public string Key { get; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Key);
}
