-- Gives the Admin role to an account that already exists (register it on the website first and verify the email).
-- Usage: replace the email below, then run:  sqlcmd -S <server> -E -I -d ePriTracker -i promote-admin.sql
SET QUOTED_IDENTIFIER ON;   -- required by the computed NormalizedEmail column index

DECLARE @Email nvarchar(255) = N'admin@your-domain.com';

DECLARE @UserId uniqueidentifier = (SELECT [UserId] FROM [User] WHERE [NormalizedEmail] = LOWER(LTRIM(RTRIM(@Email))));
DECLARE @AdminRoleId int = (SELECT [RoleId] FROM [Role] WHERE [RoleName] = N'Admin');

IF @UserId IS NULL
    THROW 50001, 'No account with this email. Register it on the website first.', 1;
IF @AdminRoleId IS NULL
    THROW 50002, 'The Admin role is missing. Run create-database.sql first.', 1;

IF NOT EXISTS (SELECT 1 FROM [UserRole] WHERE [UserId] = @UserId AND [RoleId] = @AdminRoleId)
    INSERT INTO [UserRole] ([Id], [UserId], [RoleId]) VALUES (NEWID(), @UserId, @AdminRoleId);

PRINT 'Done: the account is now an Admin (sign out and sign in again to get the new role).';
