using System;
using System.Text;
using CoreKit.Identity.Security;

if (args.Length > 0)
{
    Console.Error.WriteLine("Security error: do not pass passwords as command-line arguments (they leak in shell history and process lists).");
    Console.Error.WriteLine("Usage: HashGen < password.txt  (or run interactively to enter a masked password)");
    Environment.Exit(1);
}

string? password;
if (Console.IsInputRedirected)
{
    password = Console.In.ReadLine();
}
else
{
    Console.Error.Write("Password: ");
    var sb = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.Error.WriteLine();
            break;
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (sb.Length > 0) sb.Remove(sb.Length - 1, 1);
            continue;
        }
        if (!char.IsControl(key.KeyChar))
            sb.Append(key.KeyChar);
    }
    password = sb.ToString();
}

if (string.IsNullOrEmpty(password))
{
    Console.Error.WriteLine("Error: password cannot be empty.");
    Environment.Exit(1);
}

var hasher = new CoreKit.Identity.Security.PasswordHasher();
Console.WriteLine(hasher.Hash(password));