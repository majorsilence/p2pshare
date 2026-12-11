namespace P2PShare.Service.Web;

/// <summary>
/// <c>--add-user</c> and the other commands on the web logins. They change <c>users.json</c> and
/// exit; a running service notices the change by itself. The password is asked for twice without
/// echo, or, when standard input is not a terminal (a script, a package), read as one line.
/// </summary>
internal static class UserCommands
{
    /// <param name="readPassword">Asks the person for a password (prompt in, password out; null when there is none to read). Replaceable for tests.</param>
    /// <returns>The process exit code.</returns>
    public static int Run(
        UserCommand command, UserStore users, TextWriter output, TextWriter error, Func<string, string?> readPassword)
    {
        try
        {
            switch (command.Verb)
            {
                case UserCommand.List:
                    var names = users.Names();
                    if (names.Count == 0) output.WriteLine("There are no web users. Add one with --add-user NAME.");
                    foreach (var name in names) output.WriteLine(name);
                    return 0;

                case UserCommand.Remove:
                    if (!users.Remove(command.Name!))
                    {
                        error.WriteLine($"There is no user called {UserStore.Normalize(command.Name)}.");
                        return 1;
                    }
                    output.WriteLine($"Removed {UserStore.Normalize(command.Name)}. A running service ends their sessions within moments.");
                    return 0;

                case UserCommand.Add or UserCommand.SetPassword:
                    var normalized = UserStore.Normalize(command.Name);
                    if (command.Verb == UserCommand.Add)
                    {
                        if (!UserStore.IsValidName(normalized))
                            throw new ArgumentException($"A user name is 1 to {UserStore.MaxNameLength} letters, digits and . _ @ - (capitals count as lower case).");
                        if (users.Exists(normalized)) throw new ArgumentException($"There is already a user called {normalized}.");
                    }
                    else if (!users.Exists(normalized))
                    {
                        throw new ArgumentException($"There is no user called {normalized}.");
                    }

                    var password = readPassword($"Password for {normalized} (at least {UserStore.MinPasswordLength} characters): ");
                    if (password is null) throw new ArgumentException("No password was given.");
                    if (UserStore.CheckPassword(password, normalized) is { } problem) throw new ArgumentException(problem);
                    var again = readPassword("Again: ");
                    if (again != password) throw new ArgumentException("The two passwords are not the same.");

                    if (command.Verb == UserCommand.Add) users.Add(normalized, password);
                    else users.SetPassword(normalized, password);
                    output.WriteLine(command.Verb == UserCommand.Add
                        ? $"Added {normalized}. They can sign in at /login on the service's address."
                        : $"Changed the password of {normalized}. Browsers signed in as {normalized} will have to sign in again.");
                    return 0;

                default:
                    error.WriteLine($"Unknown command {command.Verb}.");
                    return 2;
            }
        }
        catch (ArgumentException ex)
        {
            error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"Can't change the web users: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Reads a password from the terminal without showing it, or, when input is piped, a single line (and the same line again for the confirmation).</summary>
    public static Func<string, string?> ConsoleReader(TextWriter prompts)
    {
        string? piped = null;
        return prompt =>
        {
            if (Console.IsInputRedirected)
            {
                // The first call reads the line; "Again:" gets the same one, as a script can't be asked twice.
                return piped ??= Console.In.ReadLine();
            }

            prompts.Write(prompt);
            var text = new System.Text.StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    prompts.WriteLine();
                    return text.ToString();
                }
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (text.Length > 0) text.Length--;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    text.Append(key.KeyChar);
                }
            }
        };
    }
}
