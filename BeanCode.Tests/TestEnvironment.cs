using System.Runtime.CompilerServices;
using BeanCode.Sdk;

namespace BeanCode.Tests;

/// <summary>Points the default session folder at a temp folder, so no test writes into the real ~/.beancode.</summary>
static class TestEnvironment
{
	[ModuleInitializer]
	internal static void Init() =>
		Environment.SetEnvironmentVariable(SessionStore.ConfigDirEnvironmentVariable, Path.Combine(Path.GetTempPath(), "beancode-tests-config-" + Environment.ProcessId));
}
