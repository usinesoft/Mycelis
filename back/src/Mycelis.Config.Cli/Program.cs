using Mycelis.Config;
using Mycelis.Shell;

return await ShellHost.RunAsync(args, "mycelis-config", ConfigCommands.Register);
