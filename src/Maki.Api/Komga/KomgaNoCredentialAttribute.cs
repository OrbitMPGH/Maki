namespace Maki.Api.Komga;

/// <summary>
/// Marks a Komga action that answers without a credential while somebody has the Komga API switched
/// on, because an app asks for it before it shows its sign-in form. No user is resolved, so the
/// action must answer with a constant and read nothing.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class KomgaNoCredentialAttribute : Attribute;
