using Android.App;
using Android.Runtime;

namespace JDriveCompare.App;

/// <summary>
/// Riceve il ritorno dal login nel browser. Gli intent-filter (jdrivecompare://auth e lo schema Google)
/// sono dichiarati in AndroidManifest.xml perché lo schema Google dipende dal client ID.
/// </summary>
[Register("it/jdrivecompare/app/WebAuthCallback")]
public class WebAuthCallback : WebAuthenticatorCallbackActivity
{
}
