using WinPilot.Core.Security;
using WinPilot.Core.Services;

namespace WinPilot.Uninstaller;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args.Any(a => string.Equals(a, "--clear-unlock-cred", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                LsaSecretStore.DeleteUnlockCredential();
                return 0;
            }
            catch
            {
                return 1;
            }
        }

        bool silent = args.Any(a => string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));

        if (!silent)
        {
            var confirm = MessageBox.Show(
                "Bạn có chắc muốn gỡ cài đặt hoàn toàn WinPilot?\n\n" +
                "Trình gỡ cài đặt sẽ tự động:\n" +
                "• Dừng toàn bộ tiến trình nền (kể cả chế độ trước khi mở khóa)\n" +
                "• Xóa các tác vụ WinPilot trong Task Scheduler & Registry khởi động\n" +
                "• Xóa mục WinPilot trong Windows Settings → Apps\n" +
                "• Xóa dữ liệu cấu hình, nhật ký và tệp chương trình WinPilot",
                "Gỡ cài đặt WinPilot",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            if (confirm != DialogResult.Yes)
            {
                return 0;
            }
        }

        try
        {
            var result = WindowsUninstallService.ExecuteUninstall(new UninstallOptions(
                CurrentExecutablePath: Environment.ProcessPath ?? string.Empty,
                DeleteUserData: true,
                DeleteBinaries: true));

            if (!silent)
            {
                string devNote = result.PreservedDevelopmentBinaries
                    ? "\n\n(Phát hiện thư mục mã nguồn/build phát triển nên các tệp .exe trong thư mục dev được giữ lại.)"
                    : string.Empty;

                MessageBox.Show(
                    "Đã gỡ cài đặt WinPilot hoàn toàn khỏi hệ thống." + devNote,
                    "Gỡ cài đặt hoàn tất",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            return 0;
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                MessageBox.Show(
                    $"Không thể hoàn tất gỡ cài đặt:\n{ex.Message}",
                    "Lỗi gỡ cài đặt WinPilot",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            return 1;
        }
    }
}
