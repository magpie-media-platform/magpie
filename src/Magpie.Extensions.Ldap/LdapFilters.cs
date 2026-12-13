using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Magpie.Extensions.Ldap;

internal static class LdapFilters
{
    public static string Escape(string value)
    {
        var result = new StringBuilder();
        foreach (var character in value)
        {
            result.Append(character switch
            {
                '\0' => @"\00",
                '(' => @"\28",
                ')' => @"\29",
                '*' => @"\2a",
                '\\' => @"\5c",
                _ => character.ToString()
            });
        }

        return result.ToString();
    }

    public static string User(LdapSettings settings, string username)
    {
        var login = string.Concat(settings.LoginAttributes
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(attribute => $"({attribute}={Escape(username)})"));
        return $"(&{settings.UserFilter}(|{login}))";
    }

    public static string Role(string filter, string username, string dn)
    {
        return Regex.Replace(
            filter,
            @"\{(username|dn)\}",
            match => Escape(match.Groups[1].Value == "username" ? username : dn),
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }
}
