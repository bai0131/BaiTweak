// WPF 的 XAML 标记编译会在临时项目（*_wpftmp.csproj）中重新编译全部源码，而该临时项目
// 不包含 System.IO 等隐式 using。这里显式声明全局 using，保证普通构建与标记编译行为一致。
global using System.IO;
