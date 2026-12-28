// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.SignCheck.Verification.Jar;

public static class JarError
{
    // Jars are verified concurrently, each of them on a single thread.
    [ThreadStatic]
    private static List<string> t_errors;

    private static List<string> Errors => t_errors ??= new List<string>();

    public static void AddError(string error)
    {
        Errors.Add(error);
    }

    public static void ClearErrors()
    {
        Errors.Clear();
    }

    public static bool HasErrors()
    {
        return Errors.Count() > 0;
    }
    
    public static string GetLastError()
    {
        return Errors.Last();
    }
}
