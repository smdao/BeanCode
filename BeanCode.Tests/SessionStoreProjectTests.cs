using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

public sealed class SessionStoreProjectTests
{
	[Fact]
	public void Project_folder_name_replaces_slashes_and_dots_with_dashes()
	{
		if (OperatingSystem.IsWindows())
			return;
		Assert.Equal("-Users-son-Develop-InfinetApp-SourceCode-BeanCode", SessionStore.ProjectFolderName("/Users/son/Develop/InfinetApp/SourceCode/BeanCode"));
		Assert.Equal("-Users-me-app-web", SessionStore.ProjectFolderName("/Users/me/app.web/"));
	}

	[Fact]
	public void Default_root_is_dot_beancode_projects_in_the_home_folder()
	{
		// TestEnvironment redirects it, so what is checked here is the override: $BEANCODE_CONFIG_DIR/projects.
		var configured = Environment.GetEnvironmentVariable(SessionStore.ConfigDirEnvironmentVariable);
		Assert.False(string.IsNullOrEmpty(configured));
		Assert.Equal(Path.Combine(configured!, "projects"), SessionStore.DefaultRoot);
	}

	[Fact]
	public void Other_characters_become_dashes_too_like_in_Claude_Code()
	{
		if (OperatingSystem.IsWindows())
			return;
		Assert.Equal("-Users-me-My-Apps--Fluid-src", SessionStore.ProjectFolderName("/Users/me/My Apps/@Fluid/src"));
	}

	[Fact]
	public void For_project_puts_each_working_directory_in_its_own_folder_under_the_root()
	{
		if (OperatingSystem.IsWindows())
			return;
		var store = SessionStore.ForProject("/Users/me/app", "/tmp/root");
		Assert.Equal("/tmp/root/-Users-me-app", store.Folder);
	}
}
