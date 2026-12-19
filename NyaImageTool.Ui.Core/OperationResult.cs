using System;

namespace NyaImageTool.Ui.Core
{
    /// <summary>
    /// Result of a UI-agnostic workspace operation. The GUI shows <see cref="Message"/>
    /// on success and <see cref="Error"/> on failure; no UI framework types are used here.
    /// </summary>
    public class OperationResult
    {
        public bool Success { get; }
        public string Message { get; }
        public string Error { get; }

        protected OperationResult(bool Success, string Message, string Error)
        {
            this.Success = Success;
            this.Message = Message ?? "";
            this.Error = Error ?? "";
        }

        public static OperationResult Ok(string Message = null) => new OperationResult(true, Message, null);
        public static OperationResult Fail(string Error) => new OperationResult(false, null, Error ?? "Operation failed");

        public override string ToString() => Success ? $"OK: {Message}" : $"ERROR: {Error}";
    }

    public sealed class OperationResult<T> : OperationResult
    {
        public T Value { get; }

        private OperationResult(bool Success, T Value, string Message, string Error)
            : base(Success, Message, Error)
        {
            this.Value = Value;
        }

        public static OperationResult<T> Ok(T Value, string Message = null) => new OperationResult<T>(true, Value, Message, null);
        public new static OperationResult<T> Fail(string Error) => new OperationResult<T>(false, default, null, Error);
    }
}
