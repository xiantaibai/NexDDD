using FluentValidation;

namespace InvalidCore;

/// <summary>故意通过继承和泛型约束暴露传递包中的接口。</summary>
public interface IContractLeak<T> : IValidator<T> where T : IValidationContext;
