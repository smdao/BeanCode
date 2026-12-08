using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>Something a tool needs at runtime; the app checks each one.</summary>
public enum Dependency { Network, Model, SearchProvider, WebAccess, Workspace, UserInterface, Notifications }
