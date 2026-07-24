# HybridCLR 核心原理学习与最小实现

> 通过原理文档 + 可运行的最小实现代码，理解 HybridCLR 对 il2cpp 做了什么核心改动。

## 项目结构

```
hybridclr_study/
├── HybridCLR_Principle_Analysis.md   原理文档：系统梳理四大核心改动
├── README.md                          本文件
└── min_impl/                          最小实现
    ├── PITFALLS.md                    踩坑指南：18 个坑的详细说明
    └── csharp/                        C# 可运行 demo
        ├── HybridCLRDemo.csproj
        └── Program.cs                 核心代码：6 个步骤演示完整流程
```

## 快速运行

```bash
cd min_impl/csharp
dotnet run
```

输出会分 6 个步骤演示：
1. 初始化 AOT 元数据
2. 模拟加载热更 DLL
3. IL 转寄存器 IR (Transform)
4. MethodInfo 函数指针重定向
5. 执行热更方法 (4 个测试用例)
6. 验证元数据 Hook 模式

## 核心概念

HybridCLR 把 il2cpp 从纯 AOT 运行时改造成 AOT + 解释器混合运行时，涉及四大改动：

| 改动 | demo 中的对应实现 | Program.cs 位置 |
|------|-----------------|----------------|
| Image ID 分段 + Hook 模式 | `MetadataIndex` / `GlobalMetadata` | 第一部分 |
| IL 指令集与 IR 指令集定义 | `ILOpcode` / `IROpcode` | 第二部分 |
| MethodInfo 函数指针重定向 | `MethodInfo` / `MethodRegistry` | 第三部分 |
| IL -> IR Transform | `ILToIRTransform.Transform` | 第四部分 |
| 寄存器解释器 | `Interpreter.Execute` / `Interpreter.Entry` | 第五部分 |

## 热更域代码说明

demo 中的"热更代码"是三个手工构造的 IL 方法体（真实场景中从 DLL 解析而来）：

| 方法 | 等价 C# | 演示目的 |
|------|--------|---------|
| `Compute(a,b,c)` | `return (a+b)*c` | 基本算术运算 |
| `ComputeWithLocals(a,b)` | `sum=a+b; result=sum*2; return result` | 局部变量的存取 |
| `CallAOTMethod(a,b)` | `return Square(a+b)` | 热更代码调用 AOT 代码 |

## 文档导读

- **HybridCLR_Principle_Analysis.md** -- 先读这个，建立整体认知框架
- **min_impl/csharp/Program.cs** -- 读完原理后运行 demo，对照代码理解每个机制
- **min_impl/PITFALLS.md** -- 实现时要注意的 18 个坑，按严重程度分级

## 运行环境

- .NET 8.0 SDK
