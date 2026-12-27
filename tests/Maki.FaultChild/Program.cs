using System.Reflection;

if (args.Length < 3)
{
    Console.Error.WriteLine("Usage: Maki.FaultChild <assemblyPath> <typeName> <methodName> [args...]");
    return 2;
}

var assemblyPath = args[0];
var typeName = args[1];
var methodName = args[2];
var methodArgs = args[3..];
if (methodArgs.Length >= 2 && !string.IsNullOrEmpty(methodArgs[1]))
{
    Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", methodArgs[1]);
}

var assembly = Assembly.LoadFrom(assemblyPath);
var type = assembly.GetType(typeName, throwOnError: true)!;
var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new MissingMethodException(typeName, methodName);

var result = method.Invoke(null, [methodArgs]);
return result switch
{
    Task<int> taskInt => await taskInt,
    Task task => await AwaitZero(task),
    int code => code,
    _ => 0,
};

static async Task<int> AwaitZero(Task task)
{
    await task;
    return 0;
}
