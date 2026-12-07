namespace DocuLife.Sync.Auth;

public interface ITokenProtector
{
    byte[] Protect(byte[] plain);
    byte[] Unprotect(byte[] cipher);
}
