using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace dtaq_player
{
    internal static class Program
    {
        /// <summary>
        /// 해당 애플리케이션의 주 진입점입니다.
        /// </summary>
        [STAThread]
        static void Main()
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += OnThreadException;
            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
                PlayerLog.Write("처리되지 않은 오류", args.ExceptionObject as Exception);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                PlayerSettings settings = PlayerSettings.Load(Path.Combine(AppPaths.BaseDirectory, "config.ini"));
                EmbeddedWebViewLoader.Initialize();
                Application.Run(new Form1(settings));
            }
            catch (Exception error)
            {
                PlayerLog.Write("플레이어 시작 실패", error);
                MessageBox.Show(error.Message + "\r\n\r\n로그: " + PlayerLog.FilePath,
                    "dtaq_player", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void OnThreadException(object sender, ThreadExceptionEventArgs args)
        {
            PlayerLog.Write("UI 오류", args.Exception);
            string text = args.Exception.Message + "\r\n\r\n로그: " + PlayerLog.FilePath;
            Form owner = Form.ActiveForm;
            if (owner == null && Application.OpenForms.Count > 0) owner = Application.OpenForms[0];
            if (owner != null && !owner.IsDisposed)
                MessageBox.Show(owner, text, "dtaq_player", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else
                MessageBox.Show(text, "dtaq_player", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
