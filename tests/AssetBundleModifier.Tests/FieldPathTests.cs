using AssetBundleModifier;
using Xunit;

namespace AssetBundleModifier.Tests;

public sealed class FieldPathTests
{
    private sealed class LocalizedText
    {
        public string defaultEn = "";
    }

    private sealed class KvpEntry
    {
        public LocalizedText subtitle = new();
        public string defaultEn = "";
    }

    private sealed class UserData
    {
        public ActionElement[] actions = [];
    }

    private sealed class ActionElement
    {
        public string _descriptiveName = "";
        public string _negativeDescriptiveName = "";
    }

    private sealed class DialogueAsset
    {
        public string m_text = "";
        public LocalizedText promptText = new();
        public List<KvpEntry> kvps = new();
        public UserData _userData = new();
    }

    private sealed class MockRectTransform
    {
        [UnityField("m_SizeDelta")]
        public Vector2Like sizeDelta { get; set; } = new();
    }

    private sealed class Vector2Like
    {
        public float x = 0f;
        public float y = 0f;
    }

    [Fact]
    public void SimpleMemberAndNestedChainCompileCleanly()
    {
        FieldPath simple = FieldPath.FromExpression((DialogueAsset d) => d.m_text);
        Assert.Equal("m_text", simple.ToDisplayPath());
        Assert.Equal("m_text", simple.ToDotPath());

        FieldPath nested = FieldPath.FromExpression((DialogueAsset d) => d.promptText.defaultEn);
        Assert.Equal("promptText.defaultEn", nested.ToDisplayPath());
        Assert.Equal("promptText.defaultEn", nested.ToDotPath());
    }

    [Fact]
    public void ArrayAndListIndexersWorkWithLiteralsAndLoopClosures()
    {
        FieldPath litArr = FieldPath.FromExpression((DialogueAsset d) => d._userData.actions[0]._descriptiveName);
        Assert.Equal("_userData.actions[0]._descriptiveName", litArr.ToDisplayPath());
        Assert.Equal("_userData.actions.Array.0._descriptiveName", litArr.ToDotPath());

        var captured = new List<FieldPath>();
        for (int i = 0; i < 3; i++)
        {
            captured.Add(FieldPath.FromExpression((DialogueAsset d) => d.kvps[i].subtitle.defaultEn));
        }

        Assert.Equal("kvps[0].subtitle.defaultEn", captured[0].ToDisplayPath());
        Assert.Equal("kvps[1].subtitle.defaultEn", captured[1].ToDisplayPath());
        Assert.Equal("kvps[2].subtitle.defaultEn", captured[2].ToDisplayPath());
    }

    [Fact]
    public void UnityFieldAttributeMapsPropertyToSerializedFieldName()
    {
        FieldPath path = FieldPath.FromExpression((MockRectTransform rt) => rt.sizeDelta.x);
        Assert.Equal("m_SizeDelta.x", path.ToDisplayPath());
    }

    [Fact]
    public void InvalidMethodCallInSelectorIsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            FieldPath.FromExpression((DialogueAsset d) => d.m_text.Trim()));
        Assert.Contains("Unsupported expression", ex.Message);
    }

    [Fact]
    public void IndexDependingOnRootParameterIsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            FieldPath.FromExpression((DialogueAsset d) => d.kvps[d.kvps.Count - 1].defaultEn));
        Assert.Contains("cannot reference the asset parameter", ex.Message);
    }
}
