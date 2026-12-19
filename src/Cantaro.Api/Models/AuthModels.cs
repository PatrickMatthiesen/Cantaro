namespace Cantaro.Api.Models;

public class UserDto
{
    public int Id { get; set; }
    public required string Email { get; set; }
    public DateTime CreatedAt { get; set; }
}
