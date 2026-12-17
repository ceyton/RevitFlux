using System;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Tools.Utilities;

internal static class JObjectExtensions
{
    /// <summary>Changes the object and returns it, for building replies inline.</summary>
    public static JObject Also(this JObject o, Action<JObject> change) { change(o); return o; }
}
