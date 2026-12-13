using System.Text;

namespace CarLease.Api.Services;

public static class AdminAccountProvisioner
{
    public static async Task RunAsync(IServiceProvider services, IWebHostEnvironment environment, string username, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment() && !environment.IsStaging())
            throw new InvalidOperationException("Admin provisioning is restricted to Development and Staging.");
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new InvalidOperationException("Admin provisioning requires an interactive console.");
        if (!AdminAccountService.ValidUsername(username))
            throw new ArgumentException("Username must be 3-128 ASCII letters, digits, dots, underscores or hyphens.");

        var password = ReadPassword("Temporary password (12-128 characters): ");
        var confirmation = ReadPassword("Confirm temporary password: ");
        if (password != confirmation) throw new InvalidOperationException("Passwords do not match.");
        using var scope = services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AdminAccountService>();
        await accounts.CreateAsync(username, password, cancellationToken);
        Console.WriteLine("Admin account created. The password must be changed on first sign-in.");
    }

    private static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0) value.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                if (value.Length >= 128) throw new InvalidOperationException("Password exceeds 128 characters.");
                value.Append(key.KeyChar);
            }
        }
        Console.WriteLine();
        return value.ToString();
    }
}
