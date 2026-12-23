// BveVulkan: (C) 2023-2026 1510ty
using System;
using System.Windows.Forms;
using BveEx.PluginHost.Plugins;
using BveEx.PluginHost.Plugins.Extensions;

namespace BveVulkan
{
    [Plugin(PluginType.Extension)] //BveEXの"拡張機能"であることを宣言
    [Togglable] //BveEXのバージョン/プラグイン一覧ウィンドウ内のON/OFFに対応ということを宣言
    public class Main : AssemblyPluginBase, ITogglableExtension // ON/OFF対応のためIExtensionではなくITogglableExtension
    {
        private Form mainForm;
        
        private bool _isEnabled = true;
        private bool isInitialized = false;

        public bool IsEnabled
        {
            get => _isEnabled;

            set
            {
                if (value)
                {
                    Enable();
                    _isEnabled = true;
                }
                else
                {
                    Disable();
                    _isEnabled = false;
                }
            }
            
        }
        
        //コンストラクタ(最初期時点での初期化)
        public Main(PluginBuilder builder) : base(builder)
        {

        }
        
        //BveEXから終了時に呼ばれるメソッド
        public override void Dispose()
        {
            Disable();
        }
        
        //初期化処理
        private void Enable()
        {
            mainForm = BveHacker.MainForm.Src as Form;
            MessageBox.Show("BveVulkanが有効化されました","BveVulkan - " + mainForm.Text);
            isInitialized = true;
        }
        
        //終了処理
        private void Disable()
        {
            if (isInitialized)
            {
                isInitialized = false;
                MessageBox.Show("BveVulkanが無効化されました", "BveVulkan - " + mainForm.Text);
            }
        }
        
        //Tick呼び出し(ただしPause(pキー)で止まるのでここではレンダリングしないこと)
        public override void Tick(TimeSpan elapsed)
        {
            
        }
    }
}
