using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProjectPerseus.models;
using ProjectPerseus.util;

namespace ProjectPerseusTests
{
    [TestClass]
    public class RuleFilterTest
    {
        // A fake element: field / "param:<name>" -> value.
        private static Func<string, string, string> El(params string[] kv)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i + 1 < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
            return (field, param) => d.TryGetValue(field == "Parameter" ? "param:" + param : field, out var v) ? v : null;
        }

        private static readonly Func<string, string, string> FireDoor = El("Category", "Doors", "Family", "Fire Door Single", "Level", "L01", "param:Fire Rating", "120 min");
        private static readonly Func<string, string, string> Window = El("Category", "Windows", "Family", "Awning", "Level", "L02");
        private static readonly Func<string, string, string> PlainDoor = El("Category", "Doors", "Family", "Single Flush", "Level", "L02", "param:Fire Rating", "");

        [TestMethod]
        public void EmptyFilterPassesEverything()
        {
            var f = RuleFilterNode.NewGroup();
            Assert.IsTrue(RuleFilter.IsEmpty(f));
            Assert.IsTrue(RuleFilter.Matches(f, Window));
            Assert.IsTrue(RuleFilter.Matches(null, Window));
            Assert.AreEqual("", RuleFilter.Describe(f));
        }

        [TestMethod]
        public void AllAnyNoneCombineRules()
        {
            var all = RuleFilterNode.NewGroup(RuleFilterNode.All);
            all.Children.Add(RuleFilterNode.NewRule("Category", "equals", "doors"));
            all.Children.Add(RuleFilterNode.NewRule("Family", "contains", "fire"));
            Assert.IsTrue(RuleFilter.Matches(all, FireDoor));
            Assert.IsFalse(RuleFilter.Matches(all, PlainDoor));

            all.Mode = RuleFilterNode.Any;
            Assert.IsTrue(RuleFilter.Matches(all, PlainDoor));
            Assert.IsFalse(RuleFilter.Matches(all, Window));

            all.Mode = RuleFilterNode.None;
            Assert.IsTrue(RuleFilter.Matches(all, Window));
            Assert.IsFalse(RuleFilter.Matches(all, PlainDoor));
        }

        [TestMethod]
        public void NestedGroupsWork()
        {
            // Category is one of Doors; Windows AND (Level is L01 OR Family starts with "awn")
            var root = RuleFilterNode.NewGroup(RuleFilterNode.All);
            root.Children.Add(RuleFilterNode.NewRule("Category", "one_of", "Doors; Windows"));
            var any = RuleFilterNode.NewGroup(RuleFilterNode.Any);
            any.Children.Add(RuleFilterNode.NewRule("Level", "equals", "L01"));
            any.Children.Add(RuleFilterNode.NewRule("Family", "starts_with", "awn"));
            root.Children.Add(any);
            Assert.IsTrue(RuleFilter.Matches(root, FireDoor));
            Assert.IsTrue(RuleFilter.Matches(root, Window));
            Assert.IsFalse(RuleFilter.Matches(root, PlainDoor));
            Assert.AreEqual("Category is one of \"Doors; Windows\" AND (Level is \"L01\" OR Family starts with \"awn\")", RuleFilter.Describe(root));
        }

        [TestMethod]
        public void DisabledRulesAndEmptyGroupsAreNeutral()
        {
            var root = RuleFilterNode.NewGroup(RuleFilterNode.All);
            var off = RuleFilterNode.NewRule("Category", "equals", "Walls");
            off.Enabled = false;
            root.Children.Add(off);
            root.Children.Add(RuleFilterNode.NewGroup(RuleFilterNode.Any));
            Assert.IsTrue(RuleFilter.IsEmpty(root));
            Assert.IsTrue(RuleFilter.Matches(root, Window));
            root.Children.Add(RuleFilterNode.NewRule("Category", "equals", "Doors"));
            Assert.IsFalse(RuleFilter.Matches(root, Window));
            Assert.IsTrue(RuleFilter.Matches(root, FireDoor));
        }

        [TestMethod]
        public void ParameterRulesReadParametersAndTreatMissingAsEmpty()
        {
            var rated = RuleFilterNode.NewRule("Parameter", "not_empty", parameter: "Fire Rating");
            Assert.IsTrue(RuleFilter.Matches(rated, FireDoor));
            Assert.IsFalse(RuleFilter.Matches(rated, PlainDoor));
            Assert.IsFalse(RuleFilter.Matches(rated, Window));
            var ge = RuleFilterNode.NewRule("Parameter", "ge", "90", "Fire Rating");
            Assert.IsTrue(RuleFilter.Matches(ge, FireDoor));
            Assert.IsFalse(RuleFilter.Matches(ge, PlainDoor));
        }

        [TestMethod]
        public void TextOperators()
        {
            Assert.IsTrue(RuleFilter.Matches(RuleFilterNode.NewRule("Family", "ends_with", "SINGLE"), FireDoor));
            Assert.IsTrue(RuleFilter.Matches(RuleFilterNode.NewRule("Family", "not_contains", "fire"), Window));
            Assert.IsTrue(RuleFilter.Matches(RuleFilterNode.NewRule("Family", "regex", @"^fire\s"), FireDoor));
            Assert.IsFalse(RuleFilter.Matches(RuleFilterNode.NewRule("Family", "not_regex", "fire"), FireDoor));
            Assert.IsTrue(RuleFilter.Matches(RuleFilterNode.NewRule("Category", "not_one_of", "Walls; Floors"), FireDoor));
            Assert.IsTrue(RuleFilter.Matches(RuleFilterNode.NewRule("Workset", "empty"), FireDoor));
        }

        [TestMethod]
        public void NumbersAreReadFromText()
        {
            Assert.IsTrue(RuleFilter.TryNumber("2100 mm", out double a) && a == 2100);
            Assert.IsTrue(RuleFilter.TryNumber("1,5", out double b) && Math.Abs(b - 1.5) < 1e-9);
            Assert.IsFalse(RuleFilter.TryNumber("none", out _));
        }

        [TestMethod]
        public void ValidateReportsProblems()
        {
            var root = RuleFilterNode.NewGroup();
            root.Children.Add(RuleFilterNode.NewRule("Family", "regex", "("));
            root.Children.Add(RuleFilterNode.NewRule("Parameter", "equals", "x"));
            root.Children.Add(RuleFilterNode.NewRule("Level", "gt", "high"));
            Assert.AreEqual(3, RuleFilter.Validate(root).Count);
            Assert.AreEqual(0, RuleFilter.Validate(RuleFilterNode.NewGroup()).Count);
        }

        [TestMethod]
        public void CloneIsDeep()
        {
            var root = RuleFilterNode.NewGroup();
            root.Children.Add(RuleFilterNode.NewRule("Category", "equals", "Doors"));
            var copy = root.Clone();
            copy.Children[0].Value = "Windows";
            Assert.AreEqual("Doors", root.Children[0].Value);
        }
    }
}
