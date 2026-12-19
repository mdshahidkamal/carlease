namespace CarLease.Api.Models;

public static class PaymentMethods
{
    public const string Cash = "CASH";
    public const string Zelle = "ZELLE";
    public const string CreditCard = "CREDIT_CARD";

    public static bool IsValid(string? value) => value is Cash or Zelle or CreditCard;
}
