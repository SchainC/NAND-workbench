using System;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Workbench.Core.Schedule;

namespace Workbench.Desktop.Features.Schedule
{
    // ScheduleFileWriter and ReparsePointGuard are internal to Workbench.Core; Desktop cannot edit Core visibility.
    internal static class ScheduleCoreBridge
    {
        private static readonly MethodInfo ValidateMethod = RequireMethod("Workbench.Core.Shell.ReparsePointGuard", "ValidatePath");
        private static readonly MethodInfo WriteAtomicallyMethod = RequireMethod("Workbench.Core.Schedule.ScheduleFileWriter", "WriteAtomically");

        private static MethodInfo RequireMethod(string typeName, string methodName)
        {
            Type type = typeof(ScheduleStore).Assembly.GetType(typeName, throwOnError: true)!;
            return type.GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(typeName, methodName);
        }

        public static void ValidatePath(string fullPath)
        {
            try
            {
                ValidateMethod.Invoke(null, new object[] { fullPath });
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            }
        }

        public static void WriteAtomically(string target, Action<FileStream> write, string? backup = null)
        {
            try
            {
                WriteAtomicallyMethod.Invoke(null, new object?[] { target, write, backup });
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            }
        }
    }
}
